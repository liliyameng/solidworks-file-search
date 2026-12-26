using System.IO;
using System.Runtime.InteropServices;
using SwSearch.Contracts;
using SwSearch.WebUi;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using Forms = System.Windows.Forms;

namespace SwSearch.App;

/// <summary>One immutable desktop result row, carrying the per-query hit attribution.</summary>
internal sealed class NativeResultRow
{
    internal NativeResultRow(
        string fullPath,
        SolidWorksDocumentKind kind,
        string? matchedProperty,
        string? matchedValue,
        string? originConfiguration)
    {
        FullPath = fullPath ?? throw new ArgumentNullException(nameof(fullPath));
        Kind = kind;
        MatchedProperty = matchedProperty;
        MatchedValue = matchedValue;
        OriginConfiguration = originConfiguration;
        FileName = Path.GetFileName(fullPath);
        DirectoryPath = Path.GetDirectoryName(fullPath) ?? string.Empty;
    }

    internal string FullPath { get; }
    internal SolidWorksDocumentKind Kind { get; }
    internal string? MatchedProperty { get; }
    internal string? MatchedValue { get; }
    internal string? OriginConfiguration { get; }
    internal string FileName { get; }
    internal string DirectoryPath { get; }

    internal SearchHit ToSearchHit() => new(
        FullPath,
        Kind,
        FileName,
        MatchedProperty,
        MatchedValue,
        null,
        0,
        false,
        OriginConfiguration);

    internal static NativeResultRow From(NativeShellMatchEntry entry) => new(
        entry.Path,
        entry.Kind,
        entry.MatchedProperty,
        entry.MatchedValue,
        entry.OriginConfiguration);
}

internal enum NativeResultAction
{
    Open,
    ViewProperties,
    Reveal,
    CopyPath,
}

internal sealed class NativeResultActionEventArgs(NativeResultAction action, IReadOnlyList<NativeResultRow> rows) : EventArgs
{
    internal NativeResultAction Action { get; } = action;
    internal IReadOnlyList<NativeResultRow> Rows { get; } = rows;
}

/// <summary>
/// Desktop result surface: a virtual Win32 ListView (O(1) per visible row,
/// independent of the result-set size) with five real columns including the
/// matched property name and matched property value of every row. Shell
/// authenticity is preserved through the genuine Windows Shell COM objects:
/// the system file-type icons, the Explorer context menu
/// (IShellFolder::GetUIObjectOf(IContextMenu)) and the Shell data object for
/// drag and drop (IShellFolder::GetUIObjectOf(IDataObject)), so SOLIDWORKS
/// and Explorer receive exactly what an Explorer drag would provide.
/// </summary>
internal sealed class NativeResultsListView : Forms.ListView
{
    private const int CustomCommandBase = 0x8000;
    private const int CommandViewProperties = CustomCommandBase + 1;
    private const int CommandReveal = CustomCommandBase + 2;
    private const int CommandCopyPath = CustomCommandBase + 3;
    private const int ShellCommandFirst = 1;
    private const int ShellCommandLast = 0x7FFF;

    private readonly List<NativeResultRow> _rows = [];
    private readonly Forms.ImageList _icons;
    private Forms.ListViewItem[]? _virtualItemCache;
    private int _virtualItemCacheStart = -1;
    private string _language = UiLanguage.Chinese;
    private string? _emptyText;
    private bool _hasActiveQuery = true;
    private bool _iconsLoaded;
    private int _partIconIndex = -1;
    private int _assemblyIconIndex = -1;
    private ShellItemInterop.IContextMenu2? _activeMenu2;
    private ShellItemInterop.IContextMenu3? _activeMenu3;

    internal NativeResultsListView()
    {
        View = Forms.View.Details;
        VirtualMode = true;
        FullRowSelect = true;
        // The companion NativeShellResultsColumnHeader owns clicking, sort
        // state and proportional widths; its order is this control's order.
        HeaderStyle = Forms.ColumnHeaderStyle.None;
        HideSelection = false;
        MultiSelect = true;
        ShowItemToolTips = true;
        LabelEdit = false;
        AllowColumnReorder = false;
        BorderStyle = Forms.BorderStyle.None;
        DoubleBuffered = true;
        _icons = new Forms.ImageList
        {
            ColorDepth = Forms.ColorDepth.Depth32Bit,
            ImageSize = Forms.SystemInformation.SmallIconSize,
        };
        SmallImageList = _icons;
        foreach (var column in NativeResultColumnContract.Columns)
        {
            Columns.Add(new Forms.ColumnHeader { Text = column.Label, Width = column.MinimumWidth });
        }
        VirtualListSize = 0;
    }

    internal event EventHandler<NativeResultActionEventArgs>? ActionRequested;

    internal event EventHandler<string>? ActionFailed;

    internal bool IsReady => IsHandleCreated && !IsDisposed;

    internal int RowCount => _rows.Count;

    internal IReadOnlyList<NativeResultRow> Rows => _rows;

    /// <summary>Text painted when a completed query produced no rows; null hides it.</summary>
    internal string? EmptyText
    {
        get => _emptyText;
        set
        {
            if (string.Equals(_emptyText, value, StringComparison.Ordinal))
            {
                return;
            }
            _emptyText = value;
            Invalidate();
        }
    }

    internal void ApplyLanguage(string language)
    {
        _language = string.IsNullOrEmpty(language) ? UiLanguage.Chinese : language;
        InvalidateVirtualItemCache();
        for (var index = 0; index < Columns.Count && index < NativeResultColumnContract.Columns.Count; index++)
        {
            Columns[index].Text = ColumnLabel(_language, NativeResultColumnContract.Columns[index]);
        }
        Invalidate();
    }

    internal static string ColumnLabel(string language, NativeResultColumnDefinition column)
    {
        var key = "nativeColumn." + column.Id;
        var localized = AppUiText.Get(language, key);
        return string.Equals(localized, key, StringComparison.Ordinal) ? column.Label : localized;
    }

    internal void SetColumnWidths(IReadOnlyList<int> widths)
    {
        ArgumentNullException.ThrowIfNull(widths);
        BeginUpdate();
        try
        {
            for (var index = 0; index < widths.Count && index < Columns.Count; index++)
            {
                var width = Math.Max(1, widths[index]);
                if (Columns[index].Width != width)
                {
                    Columns[index].Width = width;
                }
            }
        }
        finally
        {
            EndUpdate();
        }
    }

    internal void ReplaceRows(IReadOnlyList<NativeResultRow> rows, bool hasActiveQuery = true)
    {
        ArgumentNullException.ThrowIfNull(rows);
        BeginUpdate();
        try
        {
            _hasActiveQuery = hasActiveQuery;
            InvalidateVirtualItemCache();
            SelectedIndices.Clear();
            _rows.Clear();
            _rows.AddRange(rows);
            VirtualListSize = _rows.Count;
            if (_rows.Count != 0 && IsHandleCreated)
            {
                EnsureVisible(0);
            }
        }
        finally
        {
            EndUpdate();
        }
        Invalidate();
    }

    internal void AppendRows(IReadOnlyList<NativeResultRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        if (rows.Count == 0)
        {
            return;
        }
        InvalidateVirtualItemCache();
        _rows.AddRange(rows);
        VirtualListSize = _rows.Count;
    }

    private void InvalidateVirtualItemCache()
    {
        _virtualItemCache = null;
        _virtualItemCacheStart = -1;
    }

    internal IReadOnlyList<NativeResultRow> GetSelectedRows()
    {
        var selected = new List<NativeResultRow>(SelectedIndices.Count);
        foreach (int index in SelectedIndices)
        {
            if (index >= 0 && index < _rows.Count)
            {
                selected.Add(_rows[index]);
            }
        }
        return selected;
    }

    internal NativeResultRow? FocusedRow
    {
        get
        {
            var focused = FocusedItem?.Index ?? -1;
            if (focused >= 0 && focused < _rows.Count)
            {
                return _rows[focused];
            }
            return SelectedIndices.Count != 0 && SelectedIndices[0] < _rows.Count
                ? _rows[SelectedIndices[0]]
                : null;
        }
    }

    internal static string FormatMatchedProperty(string language, NativeResultRow row, bool hasActiveQuery = true) =>
        !string.IsNullOrEmpty(row.MatchedProperty)
            ? row.MatchedProperty
            : AppUiText.Get(language, hasActiveQuery ? "native.matchFallback" : "native.matchDash");

    internal static string FormatMatchedValue(string language, NativeResultRow row)
    {
        var value = string.IsNullOrEmpty(row.MatchedValue)
            ? AppUiText.Get(language, "native.matchDash")
            : row.MatchedValue;
        return string.IsNullOrEmpty(row.OriginConfiguration)
            ? value
            : value + "  [" + row.OriginConfiguration + "]";
    }

    internal static string FormatKind(string language, SolidWorksDocumentKind kind) =>
        AppUiText.Get(language, kind == SolidWorksDocumentKind.Assembly ? "kind.assembly" : "kind.part");

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ShellItemInterop.ApplyExplorerListViewTheme(Handle);
        EnsureIcons();
    }

    protected override void OnCacheVirtualItems(Forms.CacheVirtualItemsEventArgs e)
    {
        base.OnCacheVirtualItems(e);
        if (e.StartIndex < 0 || e.EndIndex < e.StartIndex || e.EndIndex >= _rows.Count)
        {
            return;
        }
        if (_virtualItemCache is not null &&
            e.StartIndex >= _virtualItemCacheStart &&
            e.EndIndex < _virtualItemCacheStart + _virtualItemCache.Length)
        {
            return;
        }

        var count = Math.Min(256, e.EndIndex - e.StartIndex + 1);
        var cache = new Forms.ListViewItem[count];
        for (var offset = 0; offset < count; offset++)
        {
            cache[offset] = CreateVirtualListViewItem(e.StartIndex + offset);
        }
        _virtualItemCacheStart = e.StartIndex;
        _virtualItemCache = cache;
    }

    protected override void OnRetrieveVirtualItem(Forms.RetrieveVirtualItemEventArgs e)
    {
        if (e.ItemIndex < 0 || e.ItemIndex >= _rows.Count)
        {
            e.Item = new Forms.ListViewItem(new[] { string.Empty, string.Empty, string.Empty, string.Empty, string.Empty });
            return;
        }

        var cache = _virtualItemCache;
        if (cache is not null)
        {
            var offset = e.ItemIndex - _virtualItemCacheStart;
            if ((uint)offset < (uint)cache.Length)
            {
                e.Item = cache[offset];
                return;
            }
        }

        e.Item = CreateVirtualListViewItem(e.ItemIndex);
    }

    private Forms.ListViewItem CreateVirtualListViewItem(int index)
    {
        var row = _rows[index];
        var property = FormatMatchedProperty(_language, row, _hasActiveQuery);
        var value = FormatMatchedValue(_language, row);
        var item = new Forms.ListViewItem(new[]
        {
            row.FileName,
            FormatKind(_language, row.Kind),
            property,
            value,
            row.DirectoryPath,
        });
        var iconIndex = row.Kind == SolidWorksDocumentKind.Assembly ? _assemblyIconIndex : _partIconIndex;
        if (iconIndex >= 0)
        {
            item.ImageIndex = iconIndex;
        }
        if (!Forms.SystemInformation.HighContrast)
        {
            item.UseItemStyleForSubItems = false;
            var hasPropertyHit = !string.IsNullOrEmpty(row.MatchedProperty);
            item.SubItems[2].ForeColor = hasPropertyHit
                ? System.Drawing.Color.FromArgb(15, 98, 168)
                : (_hasActiveQuery ? ForeColor : System.Drawing.SystemColors.GrayText);
            if (string.IsNullOrEmpty(row.MatchedValue))
            {
                item.SubItems[3].ForeColor = System.Drawing.SystemColors.GrayText;
            }
        }
        item.ToolTipText = string.Join(
            Environment.NewLine,
            ColumnLabel(_language, NativeResultColumnContract.Columns[2]) + ": " + property,
            ColumnLabel(_language, NativeResultColumnContract.Columns[3]) + ": " + value,
            row.FullPath);
        return item;
    }

    protected override void OnMouseDoubleClick(Forms.MouseEventArgs e)
    {
        base.OnMouseDoubleClick(e);
        if (e.Button != Forms.MouseButtons.Left)
        {
            return;
        }
        var hit = HitTest(e.Location).Item;
        if (hit is not null && hit.Index >= 0 && hit.Index < _rows.Count)
        {
            RaiseAction(NativeResultAction.Open, [_rows[hit.Index]]);
        }
    }

    protected override void OnKeyDown(Forms.KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled)
        {
            return;
        }

        if (e.KeyCode == Forms.Keys.Enter && !e.Control && !e.Alt)
        {
            var focused = FocusedRow;
            if (focused is not null)
            {
                RaiseAction(NativeResultAction.Open, [focused]);
                e.Handled = true;
            }
        }
        else if (e.Control && e.KeyCode == Forms.Keys.C)
        {
            var selected = GetSelectedRows();
            if (selected.Count != 0)
            {
                RaiseAction(NativeResultAction.CopyPath, selected);
                e.Handled = true;
            }
        }
        else if (e.Control && e.KeyCode == Forms.Keys.A)
        {
            SelectAllRows();
            e.Handled = true;
        }
        else if (e.Alt && e.KeyCode == Forms.Keys.Enter)
        {
            var focused = FocusedRow;
            if (focused is not null)
            {
                RaiseAction(NativeResultAction.ViewProperties, [focused]);
                e.Handled = true;
            }
        }
    }

    protected override void OnItemDrag(Forms.ItemDragEventArgs e)
    {
        base.OnItemDrag(e);
        var rows = GetSelectedRows();
        if (rows.Count == 0 && FocusedRow is { } focused)
        {
            rows = [focused];
        }
        if (rows.Count == 0)
        {
            return;
        }

        // Copy/Link only: a drag out of a search result must never silently
        // move the user's original model into another folder.
        const Forms.DragDropEffects allowed = Forms.DragDropEffects.Copy | Forms.DragDropEffects.Link;
        var allPaths = rows.Select(static row => row.FullPath)
            .Where(ShellFileDrop.IsSupportedSolidWorksDocument)
            .ToArray();
        if (allPaths.Length == 0)
        {
            return;
        }

        try
        {
            using var selection = ShellItemInterop.ShellSelection.TryCreate(allPaths);
            if (selection is not null &&
                selection.TryGetDataObject(Handle, out var shellData) &&
                shellData is not null)
            {
                try
                {
                    DoDragDrop(shellData, allowed);
                }
                finally
                {
                    if (Marshal.IsComObject(shellData))
                    {
                        Marshal.ReleaseComObject(shellData);
                    }
                }
                return;
            }
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or ArgumentException)
        {
            // Fall back to the plain CF_HDROP payload below.
        }

        var fallback = new Forms.DataObject();
        fallback.SetData(Forms.DataFormats.FileDrop, autoConvert: false, allPaths);
        DoDragDrop(fallback, allowed);
    }

    protected override void WndProc(ref Forms.Message m)
    {
        const int WmContextMenu = 0x007B;
        const int WmPaint = 0x000F;
        const int WmInitMenuPopup = 0x0117;
        const int WmDrawItem = 0x002B;
        const int WmMeasureItem = 0x002C;
        const int WmMenuChar = 0x0120;

        if (_activeMenu3 is not null || _activeMenu2 is not null)
        {
            if (m.Msg is WmInitMenuPopup or WmDrawItem or WmMeasureItem or WmMenuChar)
            {
                if (_activeMenu3 is not null &&
                    _activeMenu3.HandleMenuMsg2((uint)m.Msg, m.WParam, m.LParam, out var result) == 0)
                {
                    m.Result = result;
                    return;
                }
                if (_activeMenu2 is not null && m.Msg != WmMenuChar &&
                    _activeMenu2.HandleMenuMsg((uint)m.Msg, m.WParam, m.LParam) == 0)
                {
                    m.Result = m.Msg == WmInitMenuPopup ? IntPtr.Zero : (IntPtr)1;
                    return;
                }
            }
        }

        if (m.Msg == WmContextMenu)
        {
            ShowContextMenuFromMessage(m.LParam);
            return;
        }

        base.WndProc(ref m);

        if (m.Msg == WmPaint && _rows.Count == 0 && !string.IsNullOrEmpty(_emptyText))
        {
            using var graphics = CreateGraphics();
            var bounds = new System.Drawing.Rectangle(0, 18, ClientSize.Width, Math.Max(0, ClientSize.Height - 18));
            Forms.TextRenderer.DrawText(
                graphics,
                _emptyText,
                Font,
                bounds,
                System.Drawing.SystemColors.GrayText,
                Forms.TextFormatFlags.HorizontalCenter | Forms.TextFormatFlags.Top |
                Forms.TextFormatFlags.EndEllipsis | Forms.TextFormatFlags.NoPrefix);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SmallImageList = null;
            _icons.Dispose();
        }
        base.Dispose(disposing);
    }

    private void ShowContextMenuFromMessage(IntPtr lParam)
    {
        var raw = unchecked((long)lParam);
        var packed = unchecked((int)raw);
        var x = (short)(packed & 0xFFFF);
        var y = (short)((packed >> 16) & 0xFFFF);
        System.Drawing.Point screen;
        if (raw == -1 || (x == -1 && y == -1))
        {
            var focused = FocusedItem;
            var anchor = focused is not null
                ? new System.Drawing.Point(focused.Bounds.Left + 16, focused.Bounds.Bottom)
                : new System.Drawing.Point(8, 8);
            screen = PointToScreen(anchor);
        }
        else
        {
            screen = new System.Drawing.Point(x, y);
            var client = PointToClient(screen);
            var hit = HitTest(client).Item;
            if (hit is null)
            {
                return;
            }
            if (!SelectedIndices.Contains(hit.Index))
            {
                SelectedIndices.Clear();
                SelectedIndices.Add(hit.Index);
            }
        }

        var rows = GetSelectedRows();
        if (rows.Count == 0)
        {
            return;
        }
        ShowShellContextMenu(rows, screen);
    }

    private void ShowShellContextMenu(IReadOnlyList<NativeResultRow> rows, System.Drawing.Point screen)
    {
        var menu = ShellItemInterop.CreatePopupMenu();
        if (menu == IntPtr.Zero)
        {
            return;
        }

        ShellItemInterop.ShellSelection? selection = null;
        ShellItemInterop.IContextMenu? contextMenu = null;
        try
        {
            // Product commands first, then the genuine Explorer menu.
            ShellItemInterop.AppendMenu(menu, 0, (UIntPtr)CommandViewProperties,
                AppUiText.Get(_language, "native.menu.viewProperties"));
            ShellItemInterop.AppendMenu(menu, 0, (UIntPtr)CommandReveal,
                AppUiText.Get(_language, "native.menu.reveal"));
            ShellItemInterop.AppendMenu(menu, 0, (UIntPtr)CommandCopyPath,
                AppUiText.Get(_language, "native.menu.copyPath"));

            try
            {
                var allPaths = rows.Select(static row => row.FullPath).ToArray();
                selection = ShellItemInterop.ShellSelection.TryCreate(allPaths)
                    ?? ShellItemInterop.ShellSelection.TryCreate(SameFolderRows(rows));
                if (selection is not null &&
                    selection.TryGetContextMenu(Handle, out var menuObject))
                {
                    contextMenu = menuObject as ShellItemInterop.IContextMenu;
                    if (contextMenu is not null)
                    {
                        ShellItemInterop.AppendMenu(menu, ShellItemInterop.MfSeparator, UIntPtr.Zero, null);
                        var flags = ShellItemInterop.CmfNormal;
                        if ((Forms.Control.ModifierKeys & Forms.Keys.Shift) != 0)
                        {
                            flags |= ShellItemInterop.CmfExtendedVerbs;
                        }
                        var count = ShellItemInterop.GetMenuItemCount(menu);
                        _ = contextMenu.QueryContextMenu(
                            menu,
                            (uint)Math.Max(0, count),
                            ShellCommandFirst,
                            ShellCommandLast,
                            flags);
                        _activeMenu3 = menuObject as ShellItemInterop.IContextMenu3;
                        _activeMenu2 = menuObject as ShellItemInterop.IContextMenu2;
                    }
                }
            }
            catch (Exception exception) when (exception is COMException or InvalidCastException or ArgumentException)
            {
                contextMenu = null;
            }

            var command = ShellItemInterop.TrackPopupMenuEx(
                menu,
                ShellItemInterop.TpmReturnCmd | ShellItemInterop.TpmRightButton,
                screen.X,
                screen.Y,
                Handle,
                IntPtr.Zero);
            _activeMenu2 = null;
            _activeMenu3 = null;

            switch (command)
            {
                case 0:
                    return;
                case CommandViewProperties:
                    RaiseAction(NativeResultAction.ViewProperties, [rows[0]]);
                    return;
                case CommandReveal:
                    RaiseAction(NativeResultAction.Reveal, [rows[0]]);
                    return;
                case CommandCopyPath:
                    RaiseAction(NativeResultAction.CopyPath, rows);
                    return;
            }

            if (contextMenu is not null && command >= ShellCommandFirst && command <= ShellCommandLast)
            {
                var info = ShellItemInterop.CreateInvokeInfo(Handle, command - ShellCommandFirst, screen);
                var hr = contextMenu.InvokeCommand(ref info);
                if (hr < 0 && hr != unchecked((int)0x800704C7))
                {
                    ActionFailed?.Invoke(this, Marshal.GetExceptionForHR(hr)?.Message ?? hr.ToString("X8"));
                }
            }
        }
        catch (Exception exception) when (exception is COMException or InvalidCastException or ArgumentException)
        {
            ActionFailed?.Invoke(this, exception.Message);
        }
        finally
        {
            _activeMenu2 = null;
            _activeMenu3 = null;
            if (contextMenu is not null && Marshal.IsComObject(contextMenu))
            {
                Marshal.ReleaseComObject(contextMenu);
            }
            selection?.Dispose();
            ShellItemInterop.DestroyMenu(menu);
        }
    }

    private void RaiseAction(NativeResultAction action, IReadOnlyList<NativeResultRow> rows)
    {
        if (rows.Count != 0)
        {
            ActionRequested?.Invoke(this, new NativeResultActionEventArgs(action, rows));
        }
    }

    private void SelectAllRows()
    {
        if (!IsHandleCreated || _rows.Count == 0)
        {
            return;
        }
        var item = new ShellItemInterop.LvItem
        {
            StateMask = ShellItemInterop.LvisSelected,
            State = ShellItemInterop.LvisSelected,
        };
        _ = ShellItemInterop.SendMessage(Handle, ShellItemInterop.LvmSetItemState, new IntPtr(-1), ref item);
    }

    /// <summary>
    /// A Shell data object/context menu is owned by one parent folder. Keep
    /// the focused row's folder and its selected siblings.
    /// </summary>
    private IReadOnlyList<string> SameFolderRows(IReadOnlyList<NativeResultRow> rows)
    {
        var anchor = FocusedRow;
        var folder = anchor is not null && rows.Contains(anchor) ? anchor.DirectoryPath : rows[0].DirectoryPath;
        return rows
            .Where(row => string.Equals(row.DirectoryPath, folder, StringComparison.OrdinalIgnoreCase))
            .Select(static row => row.FullPath)
            .ToArray();
    }

    private void EnsureIcons()
    {
        if (_iconsLoaded)
        {
            return;
        }
        _iconsLoaded = true;
        _partIconIndex = AddExtensionIcon(".SLDPRT");
        _assemblyIconIndex = AddExtensionIcon(".SLDASM");
    }

    /// <summary>
    /// Real registered file-type icon from the Shell. SHGFI_USEFILEATTRIBUTES
    /// resolves by extension only: no file is opened and no per-file icon or
    /// thumbnail handler is loaded on the UI thread.
    /// </summary>
    private int AddExtensionIcon(string extension)
    {
        try
        {
            var info = new ShellItemInterop.ShFileInfo();
            var result = ShellItemInterop.SHGetFileInfo(
                extension,
                ShellItemInterop.FileAttributeNormal,
                ref info,
                (uint)Marshal.SizeOf<ShellItemInterop.ShFileInfo>(),
                ShellItemInterop.ShgfiIcon | ShellItemInterop.ShgfiSmallIcon | ShellItemInterop.ShgfiUseFileAttributes);
            if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero)
            {
                return -1;
            }
            try
            {
                using var icon = System.Drawing.Icon.FromHandle(info.hIcon);
                if (_icons.Images.Count == 0 && icon.Width >= 16 && icon.Height >= 16 && icon.Width <= 64 && icon.Height <= 64)
                {
                    _icons.ImageSize = icon.Size;
                }
                _icons.Images.Add((System.Drawing.Icon)icon.Clone());
                return _icons.Images.Count - 1;
            }
            finally
            {
                ShellItemInterop.DestroyIcon(info.hIcon);
            }
        }
        catch (Exception exception) when (exception is ArgumentException or ExternalException)
        {
            return -1;
        }
    }
}

/// <summary>Minimal Windows Shell COM interop for the desktop result list.</summary>
internal static class ShellItemInterop
{
    internal const uint FileAttributeNormal = 0x80;
    internal const uint ShgfiIcon = 0x100;
    internal const uint ShgfiSmallIcon = 0x1;
    internal const uint ShgfiUseFileAttributes = 0x10;
    internal const uint CmfNormal = 0x0;
    internal const uint CmfExtendedVerbs = 0x100;
    internal const uint MfSeparator = 0x800;
    internal const uint TpmReturnCmd = 0x100;
    internal const uint TpmRightButton = 0x2;
    internal const int LvmSetItemState = 0x1000 + 43;
    internal const int LvmSetExtendedListViewStyle = 0x1000 + 54;
    internal const uint LvisSelected = 0x2;
    private const uint LvsExFullRowSelect = 0x00000020;
    private const uint LvsExInfoTip = 0x00000400;
    private const uint LvsExLabelTip = 0x00004000;
    private const uint LvsExDoubleBuffer = 0x00010000;
    private const uint CmicMaskUnicode = 0x4000;
    private const uint CmicMaskPtInvoke = 0x20000000;
    private const uint CmicMaskShiftDown = 0x10000000;
    private const uint CmicMaskControlDown = 0x40000000;

    private static readonly Guid ShellFolderGuid = new("000214E6-0000-0000-C000-000000000046");
    private static readonly Guid BhidDataObject = new("B8C0BD9F-ED24-455C-83E6-D5390C4FE8C4");
    private static readonly Guid BhidSfUiObject = new("3981E225-F559-11D3-8E3A-00C04F6837D5");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct ShFileInfo
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct LvItem
    {
        public uint Mask;
        public int Item;
        public int SubItem;
        public uint State;
        public uint StateMask;
        public IntPtr Text;
        public int TextMax;
        public int Image;
        public IntPtr Param;
        public int Indent;
        public int GroupId;
        public uint Columns;
        public IntPtr ColumnFormats;
        public int Group;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct Point32
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CmInvokeCommandInfoEx
    {
        public int Size;
        public uint Mask;
        public IntPtr Hwnd;
        public IntPtr Verb;
        public IntPtr Parameters;
        public IntPtr Directory;
        public int Show;
        public uint HotKey;
        public IntPtr Icon;
        public IntPtr Title;
        public IntPtr VerbW;
        public IntPtr ParametersW;
        public IntPtr DirectoryW;
        public IntPtr TitleW;
        public Point32 Invoke;
    }

    [ComImport, Guid("000214E6-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellFolder
    {
        [PreserveSig] int ParseDisplayName(IntPtr hwnd, IntPtr bindContext, [MarshalAs(UnmanagedType.LPWStr)] string displayName, IntPtr eaten, out IntPtr pidl, IntPtr attributes);
        [PreserveSig] int EnumObjects(IntPtr hwnd, int flags, out IntPtr enumerator);
        [PreserveSig] int BindToObject(IntPtr pidl, IntPtr bindContext, ref Guid riid, out IntPtr result);
        [PreserveSig] int BindToStorage(IntPtr pidl, IntPtr bindContext, ref Guid riid, out IntPtr result);
        [PreserveSig] int CompareIDs(IntPtr parameter, IntPtr first, IntPtr second);
        [PreserveSig] int CreateViewObject(IntPtr owner, ref Guid riid, out IntPtr result);
        [PreserveSig] int GetAttributesOf(uint count, IntPtr pidls, ref uint attributes);
        [PreserveSig] int GetUIObjectOf(IntPtr owner, uint count, [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] IntPtr[] pidls, ref Guid riid, IntPtr reserved, out IntPtr result);
        [PreserveSig] int GetDisplayNameOf(IntPtr pidl, uint flags, IntPtr name);
        [PreserveSig] int SetNameOf(IntPtr hwnd, IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string name, uint flags, out IntPtr newPidl);
    }

    [ComImport, Guid("000214E4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IContextMenu
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint indexMenu, uint firstCommand, uint lastCommand, uint flags);
        [PreserveSig] int InvokeCommand(ref CmInvokeCommandInfoEx info);
        [PreserveSig] int GetCommandString(UIntPtr command, uint type, IntPtr reserved, IntPtr name, uint maximum);
    }

    [ComImport, Guid("000214F4-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IContextMenu2
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint indexMenu, uint firstCommand, uint lastCommand, uint flags);
        [PreserveSig] int InvokeCommand(ref CmInvokeCommandInfoEx info);
        [PreserveSig] int GetCommandString(UIntPtr command, uint type, IntPtr reserved, IntPtr name, uint maximum);
        [PreserveSig] int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);
    }

    [ComImport, Guid("BCFCE0A0-EC17-11D0-8D10-00A0C90F2719"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IContextMenu3
    {
        [PreserveSig] int QueryContextMenu(IntPtr menu, uint indexMenu, uint firstCommand, uint lastCommand, uint flags);
        [PreserveSig] int InvokeCommand(ref CmInvokeCommandInfoEx info);
        [PreserveSig] int GetCommandString(UIntPtr command, uint type, IntPtr reserved, IntPtr name, uint maximum);
        [PreserveSig] int HandleMenuMsg(uint message, IntPtr wParam, IntPtr lParam);
        [PreserveSig] int HandleMenuMsg2(uint message, IntPtr wParam, IntPtr lParam, out IntPtr result);
    }

    [ComImport, Guid("B63EA76D-1F85-456F-A19C-48159EFA858B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItemArray
    {
        [PreserveSig] int BindToHandler(IntPtr bindContext, ref Guid bhid, ref Guid riid, out IntPtr result);
    }

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? subAppName, string? subIdList);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr SHGetFileInfo(string path, uint attributes, ref ShFileInfo info, uint size, uint flags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(string name, IntPtr bindContext, out IntPtr pidl, uint attributesIn, out uint attributesOut);

    [DllImport("shell32.dll")]
    private static extern int SHBindToParent(IntPtr pidl, ref Guid riid, out IntPtr folder, out IntPtr lastPidl);

    [DllImport("shell32.dll")]
    private static extern int SHCreateShellItemArrayFromIDLists(
        uint count,
        [MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] IntPtr[] pidls,
        out IShellItemArray itemArray);

    [DllImport("shell32.dll")]
    private static extern IntPtr ILFindLastID(IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    [DllImport("user32.dll")]
    internal static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    internal static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll")]
    internal static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    internal static extern int GetMenuItemCount(IntPtr menu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "AppendMenuW")]
    internal static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string? text);

    [DllImport("user32.dll")]
    internal static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);

    [DllImport("user32.dll")]
    internal static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, ref LvItem item);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam);

    internal static void ApplyExplorerListViewTheme(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero)
        {
            return;
        }
        try
        {
            _ = SetWindowTheme(hwnd, "Explorer", null);
            const uint styles = LvsExDoubleBuffer | LvsExFullRowSelect | LvsExInfoTip | LvsExLabelTip;
            _ = SendMessage(hwnd, LvmSetExtendedListViewStyle, (IntPtr)styles, (IntPtr)styles);
        }
        catch (Exception exception) when (exception is DllNotFoundException or EntryPointNotFoundException or ExternalException)
        {
        }
    }

    internal static CmInvokeCommandInfoEx CreateInvokeInfo(IntPtr owner, int verbOffset, System.Drawing.Point screen)
    {
        var mask = CmicMaskUnicode | CmicMaskPtInvoke;
        if ((Forms.Control.ModifierKeys & Forms.Keys.Control) != 0) mask |= CmicMaskControlDown;
        if ((Forms.Control.ModifierKeys & Forms.Keys.Shift) != 0) mask |= CmicMaskShiftDown;
        return new CmInvokeCommandInfoEx
        {
            Size = Marshal.SizeOf<CmInvokeCommandInfoEx>(),
            Mask = mask,
            Hwnd = owner,
            Verb = (IntPtr)verbOffset,
            VerbW = (IntPtr)verbOffset,
            Show = 1,
            Invoke = new Point32 { X = screen.X, Y = screen.Y },
        };
    }

    /// <summary>
    /// Absolute PIDLs for one or more Shell items: uses fast single-folder
    /// IShellFolder::GetUIObjectOf when every item shares one parent folder,
    /// and multi-folder IShellItemArray::BindToHandler when search hits span
    /// multiple folders.
    /// </summary>
    internal sealed class ShellSelection : IDisposable
    {
        private readonly List<IntPtr> _absolute;
        private readonly IntPtr[] _children;
        private IShellFolder? _parent;
        private IShellItemArray? _itemArray;

        private ShellSelection(
            List<IntPtr> absolute,
            IntPtr[] children,
            IShellFolder? parent,
            IShellItemArray? itemArray)
        {
            _absolute = absolute;
            _children = children;
            _parent = parent;
            _itemArray = itemArray;
        }

        internal static ShellSelection? TryCreate(IReadOnlyList<string> paths)
        {
            if (paths.Count == 0)
            {
                return null;
            }

            var absolute = new List<IntPtr>(paths.Count);
            string? firstDirectory = null;
            var singleFolder = true;
            try
            {
                foreach (var path in paths)
                {
                    if (SHParseDisplayName(path, IntPtr.Zero, out var pidl, 0, out _) < 0 || pidl == IntPtr.Zero)
                    {
                        continue;
                    }
                    var directory = Path.GetDirectoryName(path) ?? string.Empty;
                    if (firstDirectory is null)
                    {
                        firstDirectory = directory;
                    }
                    else if (!string.Equals(firstDirectory, directory, StringComparison.OrdinalIgnoreCase))
                    {
                        singleFolder = false;
                    }
                    absolute.Add(pidl);
                }

                if (absolute.Count == 0)
                {
                    return null;
                }

                if (singleFolder)
                {
                    var riid = ShellFolderGuid;
                    if (SHBindToParent(absolute[0], ref riid, out var folderPointer, out _) >= 0 &&
                        folderPointer != IntPtr.Zero)
                    {
                        IShellFolder parent;
                        try
                        {
                            parent = (IShellFolder)Marshal.GetObjectForIUnknown(folderPointer);
                        }
                        finally
                        {
                            Marshal.Release(folderPointer);
                        }

                        var children = absolute.Select(ILFindLastID).ToArray();
                        return new ShellSelection(absolute, children, parent, itemArray: null);
                    }
                }

                var pidlArray = absolute.ToArray();
                if (SHCreateShellItemArrayFromIDLists((uint)pidlArray.Length, pidlArray, out var itemArray) < 0 ||
                    itemArray is null)
                {
                    FreeAll(absolute);
                    return null;
                }

                return new ShellSelection(absolute, Array.Empty<IntPtr>(), parent: null, itemArray);
            }
            catch
            {
                FreeAll(absolute);
                throw;
            }
        }

        internal bool TryGetDataObject(IntPtr owner, out ComDataObject? dataObject)
        {
            dataObject = null;
            if (TryGetUiObject(owner, typeof(ComDataObject).GUID, out var obj) && obj is ComDataObject direct)
            {
                dataObject = direct;
                return true;
            }
            if (TryBindItemArray(BhidDataObject, typeof(ComDataObject).GUID, out var arrayObj) &&
                arrayObj is ComDataObject arrayData)
            {
                dataObject = arrayData;
                return true;
            }
            return false;
        }

        internal bool TryGetContextMenu(IntPtr owner, out object? menuObject)
        {
            if (TryGetUiObject(owner, typeof(IContextMenu).GUID, out menuObject) && menuObject is not null)
            {
                return true;
            }
            return TryBindItemArray(BhidSfUiObject, typeof(IContextMenu).GUID, out menuObject) &&
                   menuObject is not null;
        }

        internal bool TryGetUiObject(IntPtr owner, Guid interfaceId, out object? result)
        {
            result = null;
            if (_parent is null)
            {
                return false;
            }

            var riid = interfaceId;
            if (_parent.GetUIObjectOf(owner, (uint)_children.Length, _children, ref riid, IntPtr.Zero, out var pointer) < 0 ||
                pointer == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                result = Marshal.GetObjectForIUnknown(pointer);
                return true;
            }
            finally
            {
                Marshal.Release(pointer);
            }
        }

        private bool TryBindItemArray(Guid bhid, Guid interfaceId, out object? result)
        {
            result = null;
            if (_itemArray is null)
            {
                return false;
            }

            var handlerId = bhid;
            var riid = interfaceId;
            if (_itemArray.BindToHandler(IntPtr.Zero, ref handlerId, ref riid, out var pointer) < 0 ||
                pointer == IntPtr.Zero)
            {
                return false;
            }

            try
            {
                result = Marshal.GetObjectForIUnknown(pointer);
                return true;
            }
            finally
            {
                Marshal.Release(pointer);
            }
        }

        public void Dispose()
        {
            if (_itemArray is not null && Marshal.IsComObject(_itemArray))
            {
                Marshal.ReleaseComObject(_itemArray);
                _itemArray = null;
            }
            if (_parent is not null)
            {
                Marshal.ReleaseComObject(_parent);
                _parent = null;
            }
            FreeAll(_absolute);
        }

        private static void FreeAll(List<IntPtr> pidls)
        {
            foreach (var pidl in pidls)
            {
                if (pidl != IntPtr.Zero)
                {
                    ILFree(pidl);
                }
            }
            pidls.Clear();
        }
    }
}
