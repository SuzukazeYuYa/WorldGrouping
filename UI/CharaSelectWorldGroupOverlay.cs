using System.Numerics;
using System.Runtime.InteropServices;
using AddonToolkit.BaseTypes;
using AddonToolkit.Classes;
using AddonToolkit.Enums;
using AddonToolkit.Nodes;
using AddonToolkit.Styles;
using AddonToolkit.Styles.Lobby.Components;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using OmenTools.Info.Game.Data;
using OmenTools.Interop.Game.Lumina;

namespace WorldGrouping.UI;

/// <summary>
/// 角色选择世界服务器界面的大区分组覆盖层：在原生 Addon <c>_CharaSelectWorldServer</c> 上
/// 用 AddonToolkit 节点重建按大区（数据中心）分组的服务器列表，每个大区单独一页、前后翻页切换。
/// 现有内存补丁与 ImGui 设置窗不受影响。
/// </summary>
internal unsafe sealed class CharaSelectWorldGroupOverlay
{
    private const string AddonName = "_CharaSelectWorldServer";

    private readonly Configuration config;

    private FlexLayoutNode? rootLayout;
    private FlexLayoutNode? contentHolder;
    private FlexLayoutNode? bottomBar;
    private DropDownNode<uint>? pagerDropDown;
    private NineGridNode? pagerDividerLine;
    private NodeBase? contentNode;
    private List<WorldItemData>? displayedWorlds;
    private readonly List<WorldListItemNode> worldRows = [];

    private int currentSelectedOriginalIndex = -1;
    private Vector2? nativeWindowSize;
    private Vector2? nativeContainerSize;

    private int currentPage;
    private bool pagingEnabled = true;
    private List<KeyValuePair<uint, IReadOnlyList<ushort>>> orderedDataCenters = [];

    public CharaSelectWorldGroupOverlay(Configuration config)
    {
        this.config = config;

        Services.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, AddonName, OnAddon);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostShow, AddonName, OnAddon);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PostRequestedUpdate, AddonName, OnAddon);
        Services.AddonLifecycle.RegisterListener(AddonEvent.PreFinalize, AddonName, OnAddon);

        // 不在这里立即刷新：DService / AddonToolkit 框架由 Plugin 异步初始化，
        // 待框架就绪后，由后续 PostSetup / PostRequestedUpdate 等事件驱动构建。
    }

    public void Dispose()
    {
        Services.AddonLifecycle.UnregisterListener(OnAddon);
        try
        {
            RestoreNativeAddon();
        }
        catch
        {
            // 卸载阶段即使原生节点恢复失败，也不能中断后续资源释放（控制器钩子等）。
        }
    }

    /// <summary>
    /// 框架初始化完成后调用一次：若世界选择窗口已处于打开状态则直接重建覆盖层；
    /// 窗口未打开时内部会按未就绪返回，避免依赖热重载后不再重发的 PostSetup 事件。
    /// 框架初始化的异步续体运行在 .NET 线程池线程上，原生 Addon 节点必须在框架（UI）线程构建，
    /// 否则原生文本节点访问空 UI 上下文会触发访问违例（0xC0000005），因此这里先排到下一次框架 tick。
    /// </summary>
    public void RefreshOverlay() => Services.Framework.RunOnTick(() => RefreshUI(true), delayTicks: 1);

    private static AtkUnitBase* GetAddon() => Addons.CharaSelectWorldServer;

    private static bool IsAddonReady()
    {
        try
        {
            var addon = GetAddon();
            return addon != null && addon->IsVisible && addon->IsFullyLoaded();
        }
        catch
        {
            // 框架（OmenTools 服务容器）未初始化或 Addon 不可用时，按未就绪处理，避免抛 NRE 中断事件与卸载流程。
            return false;
        }
    }

    private void OnAddon(AddonEvent type, AddonArgs args)
    {
        switch (type)
        {
            case AddonEvent.PreFinalize:
                DisposeCustomNodes();
                nativeWindowSize = null;
                nativeContainerSize = null;
                break;
            case AddonEvent.PostSetup:
            case AddonEvent.PostShow:
            case AddonEvent.PostRequestedUpdate:
                RefreshUI();
                break;
        }
    }

    private void RefreshUI(bool rebuildContent = false)
    {
        if (!IsAddonReady())
            return;

        var addon = GetAddon();
        var worldServer = (AddonCharaSelectWorldServer*)addon;
        var container = addon->GetNodeById(CONTAINER_NODE_ID);
        if (container == null)
            return;

        var numberArray = AtkStage.Instance()->GetNumberArrayData(NumberArrayType.CharaSelect);
        if (numberArray == null)
            return;

        var listState = numberArray->IntArray[LIST_STATE_INDEX];
        if (listState != LIST_READY_STATE || worldServer->WorldEntries.Count == 0)
        {
            DisposeCustomNodes();
            SetNativeWorldListVisible(worldServer, true);
            RestoreWindowLayout();
            return;
        }

        SetNativeWorldListVisible(worldServer, false);

        var selectedOriginalIndex = numberArray->IntArray[SELECTED_WORLD_INDEX] % MAX_WORLDS_PER_GROUP;
        currentSelectedOriginalIndex = selectedOriginalIndex;

        var allItems = BuildWorldItems(worldServer);
        orderedDataCenters = Worlds.CNDataCenterWorlds
            .Select(t => new KeyValuePair<uint, IReadOnlyList<ushort>>(
                t.DataCenterID,
                t.WorldIDs.Select(w => (ushort)w).ToList()))
            .ToList();

        pagingEnabled = !config.HideEmptyWorlds;
        var totalPages = pagingEnabled
            ? Math.Max(1, (int)Math.Ceiling(orderedDataCenters.Count / (double)PageSize))
            : 1;
        currentPage = Math.Clamp(currentPage, 0, totalPages - 1);

        var topNavButton = addon->GetNodeById(TOP_NAV_BUTTON_NODE_ID);
        var topOffset = topNavButton != null && topNavButton->IsVisible() ? TOP_NAV_OFFSET_Y : 0f;
        var contentTopOffset = topOffset + HEADER_TOP_PADDING;

        if (rootLayout is null)
        {
            rootLayout = new FlexLayoutNode
            {
                Style = UIStyles.Lobby,
                Orientation = LayoutOrientation.Vertical,
                CrossAlign = LayoutAlignment.Start,
                AutoSize = LayoutAutoSize.Both,
                ItemSpacing = ROOT_ITEM_SPACING,
            };

            // 分页头部：大区下拉，点击展开切换大区。保留框架自带底框/标签/箭头，挂在普通 FlexLayout 上（与 QuickChatPanel 下拉同模式）。
            // 注意：Lobby 下拉底框是 GoldFrame 切片，竖向边带偏大，压到 28px 高会坍塌成一条细线；Standard 底框竖向偏移为 0、可任意高度拉伸。
            var initialDcId = orderedDataCenters[Math.Clamp(currentPage, 0, orderedDataCenters.Count - 1)].Key;
            pagerDropDown = new DropDownNode<uint>
            {
                Style            = UIStyles.Standard,
                Size             = new Vector2(DEFAULT_SINGLE_COLUMN_WIDTH, PAGER_DROPDOWN_HEIGHT),
                MaxListOptions   = orderedDataCenters.Count,
                Options          = orderedDataCenters.Select(kv => kv.Key).ToList(),
                SelectedOption   = initialDcId,
                GetLabelFunction = id => LuminaWrapper.GetDataCenterName(id),
                OnOptionSelected = OnDataCenterSelected,
            };
            rootLayout.AddNode(pagerDropDown);

            // 箭头在框架构造器里固定在 y=17，按下拉高度垂直居中。
            pagerDropDown.CollapseArrowNode.Position =
                new Vector2(pagerDropDown.CollapseArrowNode.Position.X, (PAGER_DROPDOWN_HEIGHT - pagerDropDown.CollapseArrowNode.Size.Y) * 0.5f);

            // 下拉标签字体、颜色与描边对齐分组节标题：MiedingerMed 14、白色字 + 蓝色描边。
            // 注意：构造器已带 Ellipsis，不能再叠加 AutoAdjustNodeSize，两者会冲突导致标签按文字收缩成「...」。
            pagerDropDown.LabelNode.FontType = FontType.MiedingerMed;
            pagerDropDown.LabelNode.FontSize = 14;
            pagerDropDown.LabelNode.TextColorID = 1;
            pagerDropDown.LabelNode.TextOutlineColorID = 37;
            pagerDropDown.LabelNode.AddTextFlags(TextFlags.Edge);

            // 分页头部下方补一条与分组节标题同款的渐变横线（即节标题内部那条线）。
            // 根布局 CrossAlign=Start 且 AutoSize=Both，横线 NineGrid 必须给固定宽度，否则宽度塌成 0 不绘制。
            pagerDividerLine = new NineGridNode
            {
                NineGrid = PAGER_DIVIDER_SPEC,
                Size     = new Vector2(DEFAULT_SINGLE_COLUMN_WIDTH, PAGER_DIVIDER_HEIGHT),
            };
            // 对齐分组基准：分组线顶 = 标题行高 + 内部重叠；分页线顶 = 下拉高 + 根间距 + 本边距。
            // 用负边距补回「下拉比标题行高」与「根 ItemSpacing」两段额外间距，使两模式横线距顶部一致。
            var pagerDividerTopMargin = SECTION_HEADER_ROW_HEIGHT + PAGER_DIVIDER_OVERLAP
                                      - PAGER_DROPDOWN_HEIGHT - ROOT_ITEM_SPACING;
            rootLayout.AddNode(pagerDividerLine, new LayoutItemOptions
            {
                Margin = LayoutEdges.FromTop(pagerDividerTopMargin),
            });

            contentHolder = new FlexLayoutNode
            {
                Orientation = LayoutOrientation.Vertical,
                AutoSize = LayoutAutoSize.Both,
            };
            rootLayout.AddNode(contentHolder);

            bottomBar = new FlexLayoutNode
            {
                Orientation = LayoutOrientation.Horizontal,
                Justify = LayoutJustify.End,
                CrossAlign = LayoutAlignment.Center,
                AutoSize = LayoutAutoSize.Both,
            };

            var hideEmptyCheckBox = new CheckboxNode
            {
                Height = CHECKBOX_HEIGHT,
                String = "隐藏无角色服务器",
                IsChecked = config.HideEmptyWorlds,
            };
            hideEmptyCheckBox.OnClick = isChecked =>
            {
                if (config.HideEmptyWorlds == isChecked)
                    return;

                config.HideEmptyWorlds = isChecked;
                config.Save();
                RefreshUI(true);
            };
            bottomBar.AddNode(hideEmptyCheckBox);
            rootLayout.AddNode(
                bottomBar,
                new LayoutItemOptions { HorizontalAlign = LayoutAlignment.End });
        }

        if (pagerDropDown != null)
            pagerDropDown.IsVisible = pagingEnabled;

        if (pagerDividerLine != null)
            pagerDividerLine.IsVisible = pagingEnabled;

        // 分页模式下头部横线 → 第一行压到与分组列一致的 WORLD_ROW_SPACING；分组模式首项不施加顶部负边距。
        if (contentHolder != null)
        {
            rootLayout.UpdateItemOptions(contentHolder, o => o with
            {
                Margin = LayoutEdges.FromTop(pagingEnabled ? WORLD_ROW_SPACING - ROOT_ITEM_SPACING : 0f),
            });
        }
        UpdatePagerIndicator();

        rootLayout.Position = new Vector2(0f, contentTopOffset);

        if (rebuildContent || displayedWorlds is null || !displayedWorlds.SequenceEqual(allItems))
        {
            using var layoutScope = rootLayout.SuspendLayout();

            contentNode?.Dispose();
            worldRows.Clear();

            var worldContent = pagingEnabled
                ? BuildPagedColumn(allItems, selectedOriginalIndex)
                : BuildGroupedColumns(allItems, selectedOriginalIndex);

            if (worldContent.Height > MAX_LIST_HEIGHT)
            {
                var scrollNode = new ScrollingNode
                {
                    Width = worldContent.Width + SCROLLBAR_PADDING,
                    Height = MAX_LIST_HEIGHT,
                    ScrollBarVisibility = ScrollBarVisibility.Auto,
                };
                scrollNode.ContentNode.AddNode(worldContent);
                contentNode = scrollNode;
            }
            else
            {
                contentNode = worldContent;
            }

            contentHolder?.AddNode(contentNode);
            displayedWorlds = allItems;
        }

        foreach (var row in worldRows)
            row.IsSelected = row.ItemData.OriginalIndex == selectedOriginalIndex;

        if (rootLayout.ResNode->ParentNode == null)
            rootLayout.AttachNode(container);

        var targetWidth = Math.Max(BASE_WINDOW_WIDTH, (ushort)MathF.Ceiling(rootLayout.Width + WINDOW_HORIZONTAL_PADDING));
        var targetHeight = (ushort)Math.Clamp
        (
            (int)MathF.Ceiling(contentTopOffset + rootLayout.Height + WINDOW_VERTICAL_PADDING),
            MIN_WINDOW_HEIGHT,
            MAX_WINDOW_HEIGHT
        );
        ApplyWindowLayout(addon, targetWidth, targetHeight);
    }

    private void UpdatePagerIndicator()
    {
        if (pagerDropDown == null || orderedDataCenters.Count == 0)
            return;

        var index = Math.Clamp(currentPage, 0, orderedDataCenters.Count - 1);
        var dataCenterId = orderedDataCenters[index].Key;
        if (!Equals(pagerDropDown.SelectedOption, dataCenterId))
            pagerDropDown.SelectedOption = dataCenterId;
    }

    private void OnDataCenterSelected(uint dataCenterId)
    {
        var index = orderedDataCenters.FindIndex(kv => kv.Key == dataCenterId);
        if (index < 0 || currentPage == index)
            return;

        currentPage = index;
        RefreshUI(true);
    }

    /// <summary>分页模式：当前页大区的服务器单列展示（标题已在翻页头中，不再重复节标题）。</summary>
    private FlexLayoutNode BuildPagedColumn(List<WorldItemData> allItems, int selectedOriginalIndex)
    {
        var worldMap = allItems.ToDictionary(x => x.WorldID);
        var start = currentPage * PageSize;
        var pageDataCenters = orderedDataCenters.Skip(start).Take(PageSize).ToList();

        var dcWorlds = new List<WorldItemData>();
        foreach (var (_, worldIds) in pageDataCenters)
        {
            foreach (var worldId in worldIds)
            {
                if (worldMap.TryGetValue((ushort)worldId, out var item))
                    dcWorlds.Add(item);
            }
        }

        if (dcWorlds.Count == 0)
        {
            var emptyLayout = new FlexLayoutNode { AutoSize = LayoutAutoSize.Both };
            emptyLayout.AddNode(CreateEmptyHintNode(DEFAULT_SINGLE_COLUMN_WIDTH));
            return emptyLayout;
        }

        return CreateWorldListColumn(dcWorlds, selectedOriginalIndex, DEFAULT_SINGLE_COLUMN_WIDTH);
    }

    /// <summary>筛选模式：关闭分页，按大区多列展示所有有角色的服务器。</summary>
    private FlexLayoutNode BuildGroupedColumns(List<WorldItemData> allItems, int selectedOriginalIndex)
    {
        var columnsLayout = new FlexLayoutNode
        {
            Orientation = LayoutOrientation.Vertical,
            CrossAlign  = LayoutAlignment.Start,
            AutoSize    = LayoutAutoSize.Both,
            ItemSpacing = DC_COLUMN_SPACING,
        };

        var worldMap = allItems.ToDictionary(x => x.WorldID);
        var assignedWorldId = new HashSet<ushort>();

        foreach (var (_, worldIds) in orderedDataCenters)
        {
            foreach (var worldId in worldIds)
            {
                var worldKey = (ushort)worldId;
                if (worldMap.ContainsKey(worldKey))
                    assignedWorldId.Add(worldKey);
            }
        }

        using (columnsLayout.SuspendLayout())
        {
            foreach (var (dataCenterId, worldIds) in orderedDataCenters)
            {
                var dcWorlds = new List<WorldItemData>();

                foreach (var worldId in worldIds)
                {
                    var worldKey = (ushort)worldId;
                    if (!worldMap.TryGetValue(worldKey, out var item))
                        continue;

                    if (config.HideEmptyWorlds && item.CharacterCount == 0)
                        continue;

                    dcWorlds.Add(item);
                }

                if (dcWorlds.Count == 0)
                    continue;

                var sectionTitle = LuminaWrapper.GetDataCenterName(dataCenterId);
                columnsLayout.AddNode(CreateDataCenterColumn(sectionTitle, dcWorlds, selectedOriginalIndex, DEFAULT_SINGLE_COLUMN_WIDTH));
            }

            var extraWorlds = allItems
                .Where(x => !assignedWorldId.Contains(x.WorldID))
                .Where(x => !config.HideEmptyWorlds || x.CharacterCount > 0)
                .ToList();

            if (extraWorlds.Count > 0)
                columnsLayout.AddNode(CreateWorldListColumn(extraWorlds, selectedOriginalIndex));

            if (columnsLayout.Nodes.Count == 0)
                columnsLayout.AddNode(CreateEmptyHintNode(DEFAULT_SINGLE_COLUMN_WIDTH));
        }

        return columnsLayout;
    }

    private FlexLayoutNode CreateDataCenterColumn(string title, List<WorldItemData> worlds, int selectedOriginalIndex, float columnWidth = DEFAULT_SINGLE_COLUMN_WIDTH)
    {
        var column = new FlexLayoutNode
        {
            Orientation = LayoutOrientation.Vertical,
            CrossAlign = LayoutAlignment.Stretch,
            Width = columnWidth,
            AutoSize = LayoutAutoSize.Height,
            ItemSpacing = WORLD_ROW_SPACING,
        };

        using (column.SuspendLayout())
        {
            column.AddNode(new LobbySectionHeaderNode { Title = title });

            foreach (var world in worlds)
                column.AddNode(CreateWorldRowNode(world, selectedOriginalIndex, columnWidth));
        }

        return column;
    }

    private FlexLayoutNode CreateWorldListColumn(List<WorldItemData> worlds, int selectedOriginalIndex, float columnWidth = DEFAULT_SINGLE_COLUMN_WIDTH)
    {
        var column = new FlexLayoutNode
        {
            Orientation = LayoutOrientation.Vertical,
            CrossAlign = LayoutAlignment.Stretch,
            Width = columnWidth,
            AutoSize = LayoutAutoSize.Height,
            ItemSpacing = WORLD_ROW_SPACING,
        };

        using (column.SuspendLayout())
        {
            foreach (var world in worlds)
                column.AddNode(CreateWorldRowNode(world, selectedOriginalIndex, columnWidth));
        }

        return column;
    }

    private WorldListItemNode CreateWorldRowNode(WorldItemData item, int selectedOriginalIndex, float width)
    {
        var row = new WorldListItemNode(width)
        {
            ItemData = item,
            IsSelected = item.OriginalIndex == selectedOriginalIndex,
            OnClick = OnWorldItemClicked,
            OnHover = OnWorldItemHovered,
            OnHoverOut = OnWorldItemHoverOut,
        };
        worldRows.Add(row);
        return row;
    }

    private static TextNode CreateEmptyHintNode(float width) => new()
    {
        Width = width,
        Height = EMPTY_HINT_HEIGHT,
        String = "暂无可用服务器",
        Role = UITextRole.Secondary,
        AlignmentType = AlignmentType.Center,
        TextFlags = TextFlags.WordWrap | TextFlags.MultiLine,
    };

    private static void OnWorldItemClicked(WorldListItemNode node)
    {
        if (!node.HasItemData)
            return;

        var item = node.ItemData;
        var addon = GetAddon();
        if (addon == null)
            return;

        addon->PlaySoundEffect((int)CLICK_SOUND_EFFECT_ID);

        FireIntCallback(addon, CALLBACK_SELECT_WORLD, item.OriginalIndex);
        addon->FireCallbackInt(CALLBACK_CONFIRM_WORLD);
    }

    private static void OnWorldItemHovered(WorldListItemNode node)
    {
        if (!node.HasItemData)
            return;

        SendHoverWorldCallback(node.ItemData.OriginalIndex);
    }

    private void OnWorldItemHoverOut(WorldListItemNode node)
    {
        if (currentSelectedOriginalIndex < 0)
            return;

        SendHoverWorldCallback(currentSelectedOriginalIndex);
    }

    private static void SendHoverWorldCallback(int originalIndex)
    {
        var addon = GetAddon();
        if (addon == null)
            return;

        FireIntCallback(addon, CALLBACK_HOVER_WORLD, originalIndex);
    }

    private static void FireIntCallback(AtkUnitBase* addon, int callbackId, int index)
    {
        var memory = Marshal.AllocHGlobal(3 * sizeof(AtkValue));
        try
        {
            var values = (AtkValue*)memory;
            values[0].Type = AtkValueType.Int;
            values[0].Int = callbackId;
            values[1].Type = AtkValueType.Int;
            values[1].Int = 0;
            values[2].Type = AtkValueType.Int;
            values[2].Int = index;
            addon->FireCallback(3, values);
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    private void DisposeCustomNodes()
    {
        rootLayout?.Dispose();
        rootLayout = null;
        contentHolder = null;
        bottomBar = null;
        pagerDropDown = null;
        pagerDividerLine = null;
        contentNode = null;
        displayedWorlds = null;
        worldRows.Clear();
    }

    private void RestoreNativeAddon()
    {
        DisposeCustomNodes();

        if (!IsAddonReady())
        {
            nativeWindowSize = null;
            nativeContainerSize = null;
            return;
        }

        var worldServer = (AddonCharaSelectWorldServer*)GetAddon();
        SetNativeWorldListVisible(worldServer, true);
        RestoreWindowLayout();
        nativeWindowSize = null;
        nativeContainerSize = null;
    }

    private void ApplyWindowLayout(AtkUnitBase* addon, ushort width, ushort height)
    {
        if (addon == null || addon->RootNode == null)
            return;

        if (addon->RootNode->Width == width && addon->RootNode->Height == height)
            return;

        nativeWindowSize ??= new Vector2(addon->RootNode->Width, addon->RootNode->Height);

        var container = addon->GetNodeById(CONTAINER_NODE_ID);
        if (container != null)
            nativeContainerSize ??= new Vector2(container->Width, container->Height);

        var rightX = addon->X + (addon->RootNode->GetWidth() * addon->Scale);

        addon->SetSize(width, height);
        var innerContainer = addon->GetNodeById(CONTAINER_NODE_ID);
        if (innerContainer != null)
        {
            innerContainer->SetWidth((ushort)Math.Max(0, width - WINDOW_HORIZONTAL_PADDING));
            innerContainer->SetHeight((ushort)Math.Max(0, height - WINDOW_VERTICAL_PADDING));
        }

        var newX = (short)MathF.Max(0f, rightX - (width * addon->Scale));
        addon->SetPosition(newX, addon->Y);
    }

    private void RestoreWindowLayout()
    {
        if (!IsAddonReady())
            return;

        if (nativeWindowSize is not { } windowSize)
            return;

        var addon = GetAddon();
        var rightX = addon->X + (addon->RootNode->GetWidth() * addon->Scale);
        addon->SetSize((ushort)windowSize.X, (ushort)windowSize.Y);

        var container = addon->GetNodeById(CONTAINER_NODE_ID);
        if (container != null && nativeContainerSize is { } containerSize)
        {
            container->SetWidth((ushort)containerSize.X);
            container->SetHeight((ushort)containerSize.Y);
        }

        var newX = (short)MathF.Max(0f, rightX - (windowSize.X * addon->Scale));
        addon->SetPosition(newX, addon->Y);
        nativeWindowSize = null;
        nativeContainerSize = null;
    }

    private static void SetNativeWorldListVisible(AddonCharaSelectWorldServer* worldServer, bool visible)
    {
        if (worldServer->WorldList != null && worldServer->WorldList->OwnerNode != null)
            worldServer->WorldList->OwnerNode->ToggleVisibility(visible);
    }

    private static List<WorldItemData> BuildWorldItems(AddonCharaSelectWorldServer* worldServer)
    {
        var items = new List<WorldItemData>(worldServer->WorldEntries.Count);

        foreach (var entry in worldServer->WorldEntries)
        {
            items.Add(new WorldItemData(
                entry.Unk0,
                entry.WorldId,
                entry.DisplayName.ToString(),
                entry.CharacterCount));
        }

        return items;
    }

    private readonly record struct WorldItemData(
        ushort OriginalIndex,
        ushort WorldID,
        string DisplayName,
        uint CharacterCount);

    private sealed class WorldListItemNode : LayerLayoutNode
    {
        private readonly ImageNode highlightNode;
        private readonly TextNode nameNode;
        private readonly LobbyIconNode iconNode;
        private readonly TextNode countNode;
        private readonly CustomComponentNode navFocusNode;

        private WorldItemData itemData;
        private bool isSelected;
        private bool isHovered;

        public WorldListItemNode(float width)
        {
            Size = new Vector2(width, WORLD_ROW_HEIGHT);

            using var scope = SuspendLayout();

            highlightNode = new ImageNode
            {
                Texture = HoverHighlightTexture,
                IsVisible = false,
            };
            AddNode(highlightNode);

            var rowLayout = new FlexLayoutNode
            {
                Orientation = LayoutOrientation.Horizontal,
                CrossAlign = LayoutAlignment.Center,
                Padding = new LayoutEdges(10f, 0f, 8f, 0f),
                ItemSpacing = 4f,
            };

            nameNode = new TextNode
            {
                Height = WORLD_ROW_HEIGHT,
                Role = UITextRole.Body,
                FontSize = 15,
                AlignmentType = AlignmentType.Left,
                TextFlags = TextFlags.Edge | TextFlags.Ellipsis,
            };
            rowLayout.AddNode(nameNode, new LayoutItemOptions { Width = LayoutLength.Star });

            iconNode = new LobbyIconNode(LobbyIcon.ServerStatus)
            {
                Size = new Vector2(18f, 24f),
            };
            rowLayout.AddNode(iconNode);

            countNode = new TextNode
            {
                Width = 24f,
                Height = 24f,
                Role = UITextRole.Heading,
                FontSize = 14,
                AlignmentType = AlignmentType.Left,
                TextFlags = TextFlags.Edge,
            };
            rowLayout.AddNode(countNode);

            AddNode(rowLayout);

            navFocusNode = new CustomComponentNode
            {
                Size = Vector2.Zero,
                OnSelected = OnNavSelected,
                OnHoverStart = OnNavHoverStart,
                OnHoverEnd = OnNavHoverEnd,
            };
            AddNode(navFocusNode, new LayoutItemOptions
            {
                HorizontalAlign = LayoutAlignment.Start,
                VerticalAlign = LayoutAlignment.Center,
                Offset = new Vector2(2f, 0f),
            });

            AddEvent(AtkEventType.MouseOver, () =>
            {
                if (isHovered)
                    return;
                isHovered = true;
                UpdateVisualState();
                OnHover?.Invoke(this);
            });

            AddEvent(AtkEventType.MouseOut, () =>
            {
                if (!isHovered)
                    return;
                isHovered = false;
                UpdateVisualState();
                OnHoverOut?.Invoke(this);
            });

            AddEvent(AtkEventType.MouseClick, args =>
            {
                if (!args.IsLeftClick)
                    return;
                OnClick?.Invoke(this);
            });

            ShowClickableCursor = true;
        }

        public bool HasItemData { get; private set; }

        public WorldItemData ItemData
        {
            get => itemData;
            set
            {
                var shouldUpdate = !HasItemData || !itemData.Equals(value);
                itemData = value;
                HasItemData = true;
                IsVisible = true;

                if (shouldUpdate)
                    ApplyItemData(value);
            }
        }

        public bool IsSelected
        {
            get => isSelected;
            set
            {
                if (isSelected == value)
                    return;
                isSelected = value;
                UpdateVisualState();
            }
        }

        public Action<WorldListItemNode>? OnClick { get; set; }

        public Action<WorldListItemNode>? OnHover { get; set; }

        public Action<WorldListItemNode>? OnHoverOut { get; set; }

        private void ApplyItemData(WorldItemData data)
        {
            nameNode.String = data.DisplayName;
            countNode.String = data.CharacterCount.ToString();

            var alpha = data.CharacterCount > 0 ? 1f : EMPTY_WORLD_ALPHA;
            nameNode.Alpha = alpha;
            iconNode.Alpha = alpha;
            countNode.Alpha = alpha;
        }

        private void UpdateVisualState()
        {
            highlightNode.IsVisible = isHovered;
            nameNode.TextOutlineColorID = isSelected ? SELECTED_EDGE_COLOR_ID : DEFAULT_EDGE_COLOR_ID;
        }

        private void OnNavSelected() => OnClick?.Invoke(this);

        private void OnNavHoverStart()
        {
            if (isHovered)
                return;
            isHovered = true;
            UpdateVisualState();
            OnHover?.Invoke(this);
        }

        private void OnNavHoverEnd()
        {
            if (!isHovered)
                return;
            isHovered = false;
            UpdateVisualState();
            OnHoverOut?.Invoke(this);
        }
    }

    #region 常量

    private const int PageSize = 1;

    private const uint CONTAINER_NODE_ID = 2;
    private const uint TOP_NAV_BUTTON_NODE_ID = 3;
    private const int LIST_STATE_INDEX = 5;
    private const int SELECTED_WORLD_INDEX = 209;
    private const int MAX_WORLDS_PER_GROUP = 60;
    private const int LIST_READY_STATE = 1;
    private const uint CLICK_SOUND_EFFECT_ID = 1;
    private const uint DEFAULT_EDGE_COLOR_ID = 37;
    private const uint SELECTED_EDGE_COLOR_ID = 52;
    private const int WINDOW_HORIZONTAL_PADDING = 28;
    private const int WINDOW_VERTICAL_PADDING = 57;
    private const float TOP_NAV_OFFSET_Y = 32f;
    private const float HEADER_TOP_PADDING = 4f;
    private const float CHECKBOX_HEIGHT = 24f;
    private const float ROOT_ITEM_SPACING = 12f;
    private const float DC_COLUMN_SPACING = 12f;
    private const float CN_COLUMN_WIDTH = 210f;
    private const float DEFAULT_SINGLE_COLUMN_WIDTH = 246f;
    private const float WORLD_ROW_HEIGHT = 34f;
    private const float WORLD_ROW_SPACING = 4f;
    private const float PAGER_DROPDOWN_HEIGHT = 28f;
    // 分组节标题内部标题行高度（左侧标记节点 24px），用于把分页横线对齐到同一基准。
    private const float SECTION_HEADER_ROW_HEIGHT = 24f;
    private const float PAGER_DIVIDER_HEIGHT = 16f;
    // 分组横线相对标题行底部的内部重叠量（与 LobbySectionHeaderNode 一致）。
    private const float PAGER_DIVIDER_OVERLAP = -6f;
    private static readonly NineGridSpec PAGER_DIVIDER_SPEC = NineGridSpec.Single
    (
        "ui/uld/CharaSelect.tex",
        new Vector2(388.0f, 88.0f),
        new Vector2(16.0f, 16.0f),
        new Vector4(0.0f, 0.0f, 10.0f, 1.0f)
    );
    private const float MAX_LIST_HEIGHT = 460f;
    private const float SCROLLBAR_PADDING = 28f;

    private const float EMPTY_HINT_HEIGHT = 80f;
    private const float EMPTY_WORLD_ALPHA = 0.6f;

    private const ushort BASE_WINDOW_WIDTH = 274;
    private const ushort MIN_WINDOW_HEIGHT = 160;
    private const ushort MAX_WINDOW_HEIGHT = 620;

    private const int CALLBACK_HOVER_WORLD = 24;
    private const int CALLBACK_SELECT_WORLD = 25;
    private const int CALLBACK_CONFIRM_WORLD = 38;

    private static readonly TextureSlice HoverHighlightTexture = new(
        "ui/uld/CharaSelect.tex",
        new Vector2(0f, 56f),
        new Vector2(436f, 32f),
        resolveTheme: false);

    #endregion
}
