using System.Numerics;
using System.Reflection;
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
    private readonly DrConflictDetector conflictDetector;

    private FlexLayoutNode? rootLayout;
    private FlexLayoutNode? contentHolder;
    private FlexLayoutNode? bottomBar;
    private DropDownNode<uint>? pagerDropDown;
    private List<ButtonNode>? pagerPopupButtons;
    private NodeBase? contentNode;
    private List<WorldItemData>? displayedWorlds;
    private readonly List<WorldListItemNode> worldRows = [];

    private int currentSelectedOriginalIndex = -1;
    private Vector2? nativeWindowSize;
    private Vector2? nativeContainerSize;

    private int currentPage;
    private bool pagingEnabled = true;
    private List<KeyValuePair<uint, IReadOnlyList<ushort>>> orderedDataCenters = [];

    public CharaSelectWorldGroupOverlay(Configuration config, DrConflictDetector conflictDetector)
    {
        this.config = config;
        this.conflictDetector = conflictDetector;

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

    /// <summary>运行时切换服务器选择覆盖层的启停：关闭时还原原生列表，开启时重建覆盖层。</summary>
    public void SetServerSelect(bool enabled)
    {
        if (enabled)
            RefreshOverlay();
        else
            RestoreNativeAddon();
    }

    /// <summary>是否处于 DR 同功能冲突而应自动停用我方覆盖层。</summary>
    private bool ConflictActive =>
        config.AutoDisableOnDrConflict && conflictDetector.GetState() == DrConflictState.Active;

    /// <summary>DR 冲突状态变化后重新决定：冲突则还原原生列表，否则按开关重建覆盖层。</summary>
    public void ReevaluateConflict()
    {
        if (ConflictActive)
            RestoreNativeAddon();
        else if (config.EnableServerSelect)
            RefreshOverlay();
    }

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

        // 开关关闭，或检测到 DR 同功能冲突时保持原生列表，不构建覆盖层。
        if (!config.EnableServerSelect || ConflictActive)
        {
            RestoreNativeAddon();
            return;
        }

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

            // 分页头部：大区下拉，点击展开切换大区。挂在普通 FlexLayout 上（与 QuickChatPanel 下拉同模式）。
            // Style 用 Lobby（登录大厅蓝光弹窗）：触发器是原生浅色描边胶囊底框，展开弹层底色与选人面板同源。
            var initialDcId = orderedDataCenters[Math.Clamp(currentPage, 0, orderedDataCenters.Count - 1)].Key;
            pagerDropDown = new DropDownNode<uint>
            {
                Style            = UIStyles.Lobby,
                Size             = new Vector2(DEFAULT_SINGLE_COLUMN_WIDTH, PAGER_DROPDOWN_HEIGHT),
                MaxListOptions   = orderedDataCenters.Count,
                Options          = orderedDataCenters.Select(kv => kv.Key).ToList(),
                SelectedOption   = initialDcId,
                GetLabelFunction = id => LuminaWrapper.GetDataCenterName(id),
                OnOptionSelected = OnDataCenterSelected,
            };
            rootLayout.AddNode(
                pagerDropDown,
                new LayoutItemOptions { Margin = LayoutEdges.FromTop(-PAGER_DROPDOWN_HEAD_LIFT) });

            // 箭头：清掉框架时间轴（它会按自身状态覆盖旋转），朝向由我们自管。
            // 未展开朝右（0），展开朝下（π/2）；尺寸为框架默认 12 的 1.5 倍，垂直居中、右移 4px。
            var arrow = pagerDropDown.CollapseArrowNode;
            arrow.ClearTimeline();
            arrow.Size = new Vector2(ARROW_SIZE, ARROW_SIZE);
            arrow.Origin = new Vector2(ARROW_SIZE * 0.5f, ARROW_SIZE * 0.5f);
            arrow.Position = new Vector2(ARROW_X, (PAGER_DROPDOWN_HEIGHT - ARROW_SIZE) * 0.5f);
            arrow.Rotation = 0f;
            pagerDropDown.OnCollapseToggled = isCollapsed =>
                arrow.Rotation = isCollapsed ? 0f : MathF.PI / 2f;

            // 下拉标签字体、颜色与描边对齐分组节标题：MiedingerMed、白色字 + 蓝色描边。
            // 注意：构造器已带 Ellipsis，不能再叠加 AutoAdjustNodeSize，两者会冲突导致标签按文字收缩成「...」。
            pagerDropDown.LabelNode.FontType = FontType.MiedingerMed;
            pagerDropDown.LabelNode.FontSize = 16;
            pagerDropDown.LabelNode.TextColorID = 1;
            pagerDropDown.LabelNode.TextOutlineColorID = 37;
            pagerDropDown.LabelNode.AddTextFlags(TextFlags.Edge);
            // 标签在胶囊内横向、纵向都居中；标签铺满整宽，避免左缩进把文字中心带偏。
            pagerDropDown.LabelNode.AlignmentType = AlignmentType.Center;
            // 框架给标签挂的时间轴每帧会把位置硬写回 (20, 0)，覆盖手动偏移；清掉后 Position 才生效（同箭头处理）。
            pagerDropDown.LabelNode.ClearTimeline();
            pagerDropDown.LabelNode.Position =
                new Vector2(0f, PAGER_LABEL_Y_OFFSET);
            pagerDropDown.LabelNode.Size =
                new Vector2(DEFAULT_SINGLE_COLUMN_WIDTH, pagerDropDown.LabelNode.Size.Y);

            StylePagerPopupOptions();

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

        // 两模式首行等高：分组首行 = 节标题高 + 行距；分页首行 = 下拉高 + 根间距 + 本顶边距。
        // 用负边距把分页首行顶到与分组首行同一高度。
        var contentHolderTopMargin = pagingEnabled
            ? SECTION_HEADER_ROW_HEIGHT + SECTION_HEADER_LINE_OVERLAP + SECTION_HEADER_LINE_HEIGHT + WORLD_ROW_SPACING
              - PAGER_DROPDOWN_HEIGHT - ROOT_ITEM_SPACING + PAGER_DROPDOWN_HEAD_LIFT
            : 0f;
        if (contentHolder != null)
        {
            rootLayout.UpdateItemOptions(contentHolder, o => o with
            {
                Margin = LayoutEdges.FromTop(contentHolderTopMargin),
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

    /// <summary>
    /// 下拉弹层的选项按钮是 <see cref="DropDownNode{T}"/> 的私有节点，框架未开放公开引用；
    /// 通过反射取到按钮列表，把选项行的描边色、字号与对齐对齐服务器名称（描边 37、横向居中）。
    /// </summary>
    private void StylePagerPopupOptions()
    {
        if (pagerDropDown is null)
            return;

        // 每次构建都从当前下拉反射一份新按钮列表；旧下拉 Dispose 后其按钮会被回收，
        // 复用旧缓存会访问已释放节点导致异常并中断列表重建。
        pagerPopupButtons = ReflectPopupButtons(pagerDropDown);

        foreach (var button in pagerPopupButtons)
        {
            if (button is null || button.LabelNode is null)
                continue;

            var label = button.LabelNode;
            label.TextOutlineColorID = DEFAULT_EDGE_COLOR_ID;
            label.TextColorID = 1;
            label.AddTextFlags(TextFlags.Edge);
            label.FontSize = PAGER_OPTION_FONT_SIZE;
            label.AlignmentType = AlignmentType.Center;
            // 居中后按基准位置横向微调（负值左移）。
            label.Position = new Vector2(
                label.Position.X + PAGER_OPTION_LABEL_X_OFFSET,
                label.Position.Y);
        }
    }

    private static List<ButtonNode> ReflectPopupButtons(DropDownNode<uint> dropdown)
    {
        var field = typeof(DropDownNode<uint>).GetField(
            "popupButtons",
            BindingFlags.NonPublic | BindingFlags.Instance);

        return field?.GetValue(dropdown) as List<ButtonNode> ?? [];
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
        pagerPopupButtons = null;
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
    private const float PAGER_DROPDOWN_HEIGHT = 46f;
    // 触发器标题在胶囊内的纵向下移量（实测文字略偏高，向下微调，正值下移）。
    private const float PAGER_LABEL_Y_OFFSET = 2f;
    // 弹层选项行字号（抽为常量便于统一调整）。
    private const uint PAGER_OPTION_FONT_SIZE = 15;
    // 弹层选项行文字居中后相对基准位置的横向微调（负值左移）。
    private const float PAGER_OPTION_LABEL_X_OFFSET = -4f;
    // 箭头尺寸（框架默认 12 的 1.5 倍）与横向起点（默认 6 右移 4）。
    private const float ARROW_SIZE = 21f;
    private const float ARROW_X = 13f;
    // 分页下拉胶囊整体上移量（半个文字高度），下方世界列表首行由 contentHolder 边距补偿对齐。
    private const float PAGER_DROPDOWN_HEAD_LIFT = 7f;
    // 分组节标题内部标题行高度（左侧标记节点 24px），用于把分页首行对齐到同一高度。
    private const float SECTION_HEADER_ROW_HEIGHT = 24f;
    // 分组节标题内部横线高度（与 LobbySectionHeaderNode 一致）。
    private const float SECTION_HEADER_LINE_HEIGHT = 16f;
    // 分组节标题横线相对标题行底部的内部重叠量（与 LobbySectionHeaderNode 一致）。
    private const float SECTION_HEADER_LINE_OVERLAP = -6f;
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
