using System;
using System.Collections.Specialized;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using AvaloniaEdit;
using AvaloniaEdit.CodeCompletion;
using AvaloniaEdit.Highlighting;
using DataTray.App.Completion;
using DataTray.App.Controls;
using DataTray.App.Converters;
using DataTray.App.ViewModels;
using DataTray.Core.Export;
using DataTray.Core.Editing;
using DataTray.Core.Shortcuts;

namespace DataTray.App.Views;

/// <summary>
/// The content of one editor tab. Owns the AvaloniaEdit ↔ VM.Sql sync (query mode), the
/// per-result-set DataGrid columns, and the save-review dialog. Kept free of the AvaloniaEdit
/// document type on the VM side (see Notes §3/§6).
/// </summary>
public partial class DocumentView : UserControl
{
    private DocumentViewModel? _viewModel;
    private TextEditor? _sqlEditor;
    private DataGrid? _resultsGrid;
    private bool _syncingSql;
    private int _currentColumnIndex;
    private EditableRow? _currentRow;
    private CompletionWindow? _completionWindow;

    // Query-editor/Result-grid split (SE-283). One DocumentView instance is reused across all query tabs
    // (DataContext just swaps), so the live height lives here — not on the VM — or switching tabs would
    // snap the row back to whatever that tab's VM happened to load at construction time.
    private const int EditorRowIndex = 1;
    private const double DefaultEditorHeight = 260;
    private const double EditorMinHeight = 120;
    private const double ResultMinBody = 150; // grid space kept while dragging the editor taller
    private double _editorHeight = DefaultEditorHeight;
    private bool _editorHeightLoaded;
    private bool _editorDragging;
    private double _editorDragStartY;
    private double _editorDragStartHeight;

    // Plugin pane column (SE-299). The width lives on the slot, so each pane keeps its own size.
    private bool _paneDragging;
    private double _paneDragStartX;
    private double _paneDragStartWidth;
    private DateTimeOffset? _lastLinkedWrite;
    private readonly List<KeyBinding> _paneKeyBindings = [];

    public DocumentView()
    {
        InitializeComponent();

        _sqlEditor = this.FindControl<TextEditor>("SqlEditor");
        if (_sqlEditor is not null)
        {
            _sqlEditor.SyntaxHighlighting = HighlightingManager.Instance.GetDefinition("TSQL");

            // AvaloniaEdit turns anything that looks like a mail address or a URL into a hyperlink, which
            // recolours it — so 'click@codesnippets.com' inside a string literal came out link-blue while
            // '333@sss' stayed string-coloured. This is SQL, not prose: nothing here is clickable, so the
            // syntax highlighting alone decides the colour.
            _sqlEditor.Options.EnableEmailHyperlinks = false;
            _sqlEditor.Options.EnableHyperlinks = false;

            ApplyEditorSyntaxTheme();
            ActualThemeVariantChanged += (_, _) => ApplyEditorSyntaxTheme();
            _sqlEditor.TextChanged += OnEditorTextChanged;
            _sqlEditor.TextArea.TextEntered += OnSqlTextEntered;
            _sqlEditor.KeyDown += OnSqlEditorKeyDown;
            // Tunnel: AvaloniaEdit's own undo/redo runs in a TextArea KeyDown handler and ignores IsReadOnly.
            _sqlEditor.AddHandler(KeyDownEvent, OnSqlEditorPreviewKeyDown, RoutingStrategies.Tunnel);
            _sqlEditor.TextArea.Caret.PositionChanged += OnCaretPositionChanged;
            _sqlEditor.TextArea.SelectionChanged += OnEditorSelectionChanged;
        }

        _resultsGrid = this.FindControl<DataGrid>("ResultsGrid");
        if (_resultsGrid is not null)
        {
            _resultsGrid.Sorting += OnGridSorting;
            _resultsGrid.CellPointerPressed += OnCellPointerPressed;
            _resultsGrid.DoubleTapped += OnGridDoubleTapped;
            _resultsGrid.LoadingRow += OnLoadingRow;
        }

        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
    }

    // Focus the SQL editor when a query tab opens so you can type immediately (no click needed).
    private void OnLoaded(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is { IsQueryMode: true })
        {
            _sqlEditor?.Focus();
        }
    }

    // Number the rows in the row header (1-based, current grid position) as they're realized.
    private static void OnLoadingRow(object? sender, DataGridRowEventArgs e) =>
        e.Row.Header = (e.Row.Index + 1).ToString();

    // Browse mode pages server-side, so a header click must re-query with ORDER BY over the whole
    // table — not client-sort the current page. Cancel the built-in sort and drive the VM instead.
    private async void OnGridSorting(object? sender, DataGridColumnEventArgs e)
    {
        // Browse sorts server-side (whole table, ORDER BY); monitor sorts the materialised list
        // client-side. Either way the built-in DataGrid sort is bypassed.
        if (_viewModel is { IsBrowseMode: true } browse)
        {
            e.Handled = true;
            if (e.Column.Tag is string baseColumn)
            {
                await browse.SortByAsync(baseColumn);
            }
        }
        else if (_viewModel is { IsMonitorMode: true } monitor)
        {
            e.Handled = true;
            if (e.Column.Tag is string column)
            {
                // Defer past this Sorting event: SortMonitorBy rebuilds the grid columns, which must not
                // happen while the DataGrid is mid-sort (browse gets this deferral for free via its await).
                Avalonia.Threading.Dispatcher.UIThread.Post(() => monitor.SortMonitorBy(column));
            }
        }
    }

    // Track the cell under the cursor so the context-menu actions (Copy cell / Set NULL / GUID) and the
    // double-click value viewer know which cell they act on.
    private void OnCellPointerPressed(object? sender, DataGridCellPointerPressedEventArgs e)
    {
        if (sender is not DataGrid grid)
        {
            return;
        }

        var columnIndex = grid.Columns.IndexOf(e.Column);
        if (e.Row.DataContext is EditableRow row && columnIndex >= 0 && columnIndex < row.Cells.Count)
        {
            _currentColumnIndex = columnIndex;
            _currentRow = row;
            // Feed the column half of the selection through; the row half rides on VM.SelectedRow.
            if (_viewModel is not null)
            {
                _viewModel.SelectedColumnIndex = columnIndex;
            }
        }
    }

    // Double-click a cell to open its full value in a standalone, non-modal window (long text / JSON read
    // comfortably) — several can be open at once for side-by-side comparison.
    private void OnGridDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (_resultsGrid is null || _currentRow is not { } row
            || _currentColumnIndex < 0 || _currentColumnIndex >= row.Cells.Count
            || TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var column = _currentColumnIndex < _resultsGrid.Columns.Count
            ? _resultsGrid.Columns[_currentColumnIndex].Header?.ToString() ?? string.Empty
            : string.Empty;

        var title = string.IsNullOrEmpty(column) ? _viewModel?.Loc["CellValue"] ?? "Cell value" : column;
        var copyLabel = _viewModel?.Loc["Copy"] ?? "Copy";
        var copiedLabel = _viewModel?.Loc["CopiedToClipboard"] ?? "Copied";
        new CellValueWindow(title, DocumentViewModel.FormatCellValue(row.Cells[_currentColumnIndex].Value), copyLabel, copiedLabel)
            .Show(owner);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.QueryPanes.CollectionChanged -= OnQueryPanesChanged;
        }

        _viewModel = DataContext as DocumentViewModel;
        _lastLinkedWrite = null;
        RebuildPaneKeyBindings();
        if (_viewModel is null)
        {
            return;
        }

        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.QueryPanes.CollectionChanged += OnQueryPanesChanged;
        _viewModel.SaveReviewRequested = ShowSaveReviewAsync;
        _viewModel.ConfirmRequested = ShowConfirmAsync;
        _viewModel.CellActionRequested = ShowCellActionDialogAsync;

        // Seed the live split height once from whichever tab is bound first — a persisted drag applies to
        // every tab (see the field comment above), so later tabs must not overwrite it with their own read.
        if (!_editorHeightLoaded)
        {
            _editorHeightLoaded = true;
            _editorHeight = _viewModel.EditorHeight ?? DefaultEditorHeight;
        }

        // The TabControl reuses one DocumentView across tabs (swapping DataContext), so the SQL
        // editor row must be set BOTH ways: collapsed for browse, restored for query. Otherwise a
        // browse tab collapses the row and every later query tab shows no SQL pane.
        if (this.FindControl<Grid>("RootGrid") is { } grid)
        {
            // The SQL editor row only belongs to query mode — collapse it for browse AND monitor so the
            // grid isn't pushed down under a tall empty gap.
            grid.RowDefinitions[EditorRowIndex].Height = _viewModel.IsQueryMode
                ? new GridLength(_editorHeight)
                : new GridLength(0);
        }

        if (_sqlEditor is not null && _viewModel.EditorFontSize is { } fontSize)
        {
            _sqlEditor.FontSize = fontSize;
        }

        PushSqlToEditor(tabSwitched: true);
        RebuildResultColumns();
        RebuildViewerControl();
    }

    // --- Query-editor/Result-grid split (SE-283) ----------------------------------------------------------
    // Same hand-rolled drag as the subsystem-panel splitter (MainView.axaml.cs, SE-170): the splitter's Auto
    // neighbour (the edit toolbar row) isn't the row we want to trade pixels with, so we resize the editor
    // row directly and let the result grid — the only remaining star row — absorb the difference.

    private void OnEditorSplitterPressed(object? sender, PointerPressedEventArgs e)
    {
        if (this.FindControl<Grid>("RootGrid") is not { } grid)
        {
            return;
        }

        _editorDragging = true;
        _editorDragStartY = e.GetPosition(grid).Y;
        _editorDragStartHeight = grid.RowDefinitions[EditorRowIndex].ActualHeight;
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnEditorSplitterMoved(object? sender, PointerEventArgs e)
    {
        if (!_editorDragging || this.FindControl<Grid>("RootGrid") is not { } grid)
        {
            return;
        }

        // The splitter sits below the editor, so dragging down (positive delta) grows it.
        var delta = e.GetPosition(grid).Y - _editorDragStartY;
        _editorHeight = Math.Clamp(_editorDragStartHeight + delta, EditorMinHeight, MaxEditorHeight(grid));
        grid.RowDefinitions[EditorRowIndex].Height = new GridLength(_editorHeight);
    }

    private void OnEditorSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_editorDragging)
        {
            return;
        }

        _editorDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
        _viewModel?.PersistEditorHeight(_editorHeight);
    }

    // The tallest the editor may get: whatever is left after the toolbar, edit-toolbar, result-tab strip,
    // paging bar and a minimum grid body — so growing it never squeezes the result grid to nothing.
    private static double MaxEditorHeight(Grid grid)
    {
        var reserved = grid.RowDefinitions[0].ActualHeight
                     + grid.RowDefinitions[3].ActualHeight
                     + grid.RowDefinitions[4].ActualHeight
                     + grid.RowDefinitions[6].ActualHeight
                     + ResultMinBody;
        return Math.Max(EditorMinHeight, grid.Bounds.Height - reserved);
    }

    // --- Plugin pane column (SE-299) ----------------------------------------------------------------------

    private void OnPaneSplitterPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel?.OpenPane is not { } pane || this.FindControl<Grid>("PaneRow") is not { } row)
        {
            return;
        }

        _paneDragging = true;
        _paneDragStartX = e.GetPosition(row).X;
        _paneDragStartWidth = pane.Width;
        e.Pointer.Capture(sender as IInputElement);
        e.Handled = true;
    }

    private void OnPaneSplitterMoved(object? sender, PointerEventArgs e)
    {
        if (!_paneDragging || _viewModel?.OpenPane is not { } pane || this.FindControl<Grid>("PaneRow") is not { } row)
        {
            return;
        }

        // The splitter sits right of the pane, so dragging right grows it; the editor keeps a minimum.
        pane.Width = PaneColumnWidth.Clamp(_paneDragStartWidth + e.GetPosition(row).X - _paneDragStartX, row.Bounds.Width);
    }

    // A narrower window must not squeeze the editor below its minimum, so the open pane gives way.
    private void OnPaneRowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (_viewModel?.OpenPane is { } pane)
        {
            pane.Width = PaneColumnWidth.Clamp(pane.Width, e.NewSize.Width);
        }
    }

    private void OnPaneSplitterReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_paneDragging)
        {
            return;
        }

        _paneDragging = false;
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnQueryPanesChanged(object? sender, NotifyCollectionChangedEventArgs e) => RebuildPaneKeyBindings();

    // Each pane's own shortcut toggles it, in query tabs only (the VM already dropped malformed ones).
    private void RebuildPaneKeyBindings()
    {
        foreach (var binding in _paneKeyBindings)
        {
            KeyBindings.Remove(binding);
        }

        _paneKeyBindings.Clear();
        if (_viewModel is not { IsQueryMode: true } vm)
        {
            return;
        }

        foreach (var slot in vm.QueryPanes)
        {
            if (slot.Gesture is not { } gesture)
            {
                continue;
            }

            var binding = new KeyBinding { Gesture = gesture, Command = vm.TogglePaneCommand, CommandParameter = slot };
            _paneKeyBindings.Add(binding);
            KeyBindings.Add(binding);
        }
    }

    private void OnLinkCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_sqlEditor is not null && _viewModel is not null)
        {
            _ = CopyFeedback.CopyAsync(this, _sqlEditor.Text, _viewModel.Loc["CopiedToClipboard"]);
        }
    }

    private async Task<bool> ShowSaveReviewAsync(string sql)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _viewModel is null)
        {
            return false;
        }

        var dialog = new SaveReviewDialog(_viewModel.Loc, sql);
        return await dialog.ShowDialog<bool>(owner);
    }

    // Exports the grid's current selection, or the whole active result set when nothing is selected —
    // same selection source as RecomputeAggregation. Format dialog first, then a save-file picker.
    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _viewModel is null || _resultsGrid is null)
        {
            return;
        }

        var selected = _resultsGrid.SelectedItems.OfType<EditableRow>().ToList();
        var isSelection = selected.Count > 0;
        var rowCount = isSelection ? selected.Count : _viewModel.Editable?.Rows.Count ?? 0;
        if (rowCount == 0)
        {
            return;
        }

        var formatDialog = new ExportDialog(_viewModel.Loc, rowCount, isSelection);
        var format = await formatDialog.ShowDialog<ExportFormat?>(owner);
        if (format is not { } chosenFormat)
        {
            return;
        }

        var text = _viewModel.BuildExportText(chosenFormat, isSelection ? selected : null);
        var (extension, typeName) = chosenFormat switch
        {
            ExportFormat.Csv => ("csv", "CSV"),
            ExportFormat.Json => ("json", "JSON"),
            _ => ("sql", "SQL")
        };

        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            SuggestedFileName = $"export.{extension}",
            FileTypeChoices = [new FilePickerFileType(typeName) { Patterns = [$"*.{extension}"] }]
        });

        if (file is null)
        {
            return;
        }

        await using var stream = await file.OpenWriteAsync();
        await using var writer = new StreamWriter(stream);
        await writer.WriteAsync(text);
    }

    // Set the last-clicked column of each selected row to SQL NULL (a pending edit until Save).
    private void OnSetNullClick(object? sender, RoutedEventArgs e) =>
        SetCellsInSelection(cell => cell.SetNull());

    // The counterpart to Set NULL: an empty string is a value, and on a NULL cell the editor alone cannot
    // express it — empty text there deliberately leaves the NULL alone (SE-29).
    private void OnSetEmptyClick(object? sender, RoutedEventArgs e) =>
        SetCellsInSelection(cell => cell.SetEmpty());

    private void SetCellsInSelection(Action<EditableCell> apply)
    {
        if (_viewModel is not { IsResultEditable: true } || _resultsGrid is null)
        {
            return;
        }

        // Prefer the multi-row selection; fall back to the right-clicked cell's row when nothing's selected.
        var rows = _resultsGrid.SelectedItems.OfType<EditableRow>().ToList();
        if (rows.Count == 0 && _currentRow is not null)
        {
            rows.Add(_currentRow);
        }

        foreach (var row in rows)
        {
            if (_currentColumnIndex >= 0 && _currentColumnIndex < row.Cells.Count)
            {
                apply(row.Cells[_currentColumnIndex]);
            }
        }
    }

    // Monitor row actions. The right-click that opens the context menu also fires OnCellPointerPressed,
    // so _currentRow is the row under the cursor. Kill/Cancel confirm (destructive) inside the VM.
    private void OnKillSessionClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && _currentRow is not null)
        {
            _ = _viewModel.KillSessionAsync(_currentRow);
        }
    }

    private void OnCancelQueryClick(object? sender, RoutedEventArgs e)
    {
        if (_viewModel is not null && _currentRow is not null)
        {
            _ = _viewModel.CancelQueryAsync(_currentRow);
        }
    }

    // Leave the monitor's own polling session visible but with Kill/Cancel disabled (Rick's decision #3),
    // so you can't shoot down the very connection driving the refresh.
    private void OnGridContextMenuOpening(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_viewModel is not { IsMonitorMode: true } || sender is not ContextMenu menu)
        {
            return;
        }

        var enabled = _currentRow is not null && !_viewModel.IsOwnSession(_currentRow);
        foreach (var item in menu.Items.OfType<MenuItem>())
        {
            if (item.Name is "KillSessionItem" or "CancelQueryItem")
            {
                item.IsEnabled = enabled;
            }
        }
    }

    // Show a provider-owned cell-action dialog (e.g. MSSQL's blocking-session view) in the shared chrome.
    private async Task ShowCellActionDialogAsync(NodeInfoDialogViewModel dialogViewModel)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner)
        {
            return;
        }

        var dialog = new NodeInfoDialog { DataContext = dialogViewModel };
        await dialog.ShowDialog(owner);
    }

    // A link cell (provider-declared action) was clicked: open its dialog. The Tag carries the column index
    // and the button's DataContext is the row.
    private void OnCellActionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int index, DataContext: EditableRow row } && _viewModel is not null)
        {
            _ = _viewModel.OpenCellActionAsync(index, row);
        }
    }

    // Yes/no confirmation for a destructive monitor action; Yes → true, No/closed → false.
    private async Task<bool> ShowConfirmAsync(string title, string message)
    {
        if (TopLevel.GetTopLevel(this) is not Window owner || _viewModel is null)
        {
            return false;
        }

        var dialog = new ConfirmDialog(title, message, _viewModel.Loc["Yes"], _viewModel.Loc["No"]);
        return await dialog.ShowDialog<bool>(owner);
    }

    private void OnCopyCellClick(object? sender, RoutedEventArgs e) => _ = CopyCellAsync();

    // Copy just the value of the cell under the cursor (tracked by OnCellPointerPressed, which also fires
    // on the right-click that opens this menu).
    private async Task CopyCellAsync()
    {
        if (_currentRow is null
            || _currentColumnIndex < 0
            || _currentColumnIndex >= _currentRow.Cells.Count)
        {
            return;
        }

        var value = _currentRow.Cells[_currentColumnIndex].Value;
        await CopyFeedback.CopyAsync(this, CellValueFormatter.Format(value), _viewModel?.Loc["CopiedToClipboard"] ?? "Copied");
    }

    private void OnCopyClick(object? sender, RoutedEventArgs e) => _ = CopyTsvAsync(includeHeaders: false);

    private void OnCopyWithHeadersClick(object? sender, RoutedEventArgs e) => _ = CopyTsvAsync(includeHeaders: true);

    // Plain tab-separated copy of the selected rows (or the whole result), the everyday clipboard action.
    private async Task CopyTsvAsync(bool includeHeaders)
    {
        if (_viewModel is null || _resultsGrid is null)
        {
            return;
        }

        var selected = _resultsGrid.SelectedItems.OfType<EditableRow>().ToList();
        var text = _viewModel.BuildClipboardTsv(includeHeaders, selected.Count > 0 ? selected : null);
        if (text.Length > 0)
        {
            await CopyFeedback.CopyAsync(this, text, _viewModel.Loc["CopiedToClipboard"]);
        }
    }

    private void OnCopyAsCsvClick(object? sender, RoutedEventArgs e) => _ = CopyResultAsync(ExportFormat.Csv);

    private void OnCopyAsMarkdownClick(object? sender, RoutedEventArgs e) => _ = CopyResultAsync(ExportFormat.Markdown);

    private void OnCopyAsInsertClick(object? sender, RoutedEventArgs e) => _ = CopyResultAsync(ExportFormat.Sql);

    private void OnCopyAsHtmlClick(object? sender, RoutedEventArgs e) => _ = CopyResultAsync(ExportFormat.Html);

    // SQL-editor context menu: standard edit actions (AvaloniaEdit ships no default menu) …
    private void OnEditorCutClick(object? sender, RoutedEventArgs e) => _sqlEditor?.Cut();

    private void OnEditorCopyClick(object? sender, RoutedEventArgs e) => _sqlEditor?.Copy();

    private void OnEditorPasteClick(object? sender, RoutedEventArgs e) => _sqlEditor?.Paste();

    private void OnEditorSelectAllClick(object? sender, RoutedEventArgs e) => _sqlEditor?.SelectAll();

    // … plus Generate GUID: insert a fresh v4 (random) or v7 (time-ordered) GUID at the caret,
    // replacing any current selection.
    private void OnGenerateGuidV4Click(object? sender, RoutedEventArgs e) => InsertGuid(Guid.NewGuid());

    private void OnGenerateGuidV7Click(object? sender, RoutedEventArgs e) => InsertGuid(Guid.CreateVersion7());

    private void InsertGuid(Guid guid)
    {
        if (_sqlEditor is null or { IsReadOnly: true })
        {
            return;
        }

        var text = guid.ToString();
        var selection = _sqlEditor.TextArea.Selection;
        if (!selection.IsEmpty)
        {
            selection.ReplaceSelectionWithText(text);
        }
        else
        {
            _sqlEditor.Document.Insert(_sqlEditor.CaretOffset, text);
        }

        _sqlEditor.Focus();
    }

    // Grid-cell Generate GUID: set the current column of each selected row (or the right-clicked cell's
    // row) to a fresh, unique GUID. Editable grids only (menu item is hidden otherwise).
    private void OnGridGuidV4Click(object? sender, RoutedEventArgs e) => SetCellsGuid(version7: false);

    private void OnGridGuidV7Click(object? sender, RoutedEventArgs e) => SetCellsGuid(version7: true);

    private void SetCellsGuid(bool version7)
    {
        if (_viewModel is not { IsResultEditable: true } || _resultsGrid is null)
        {
            return;
        }

        var rows = _resultsGrid.SelectedItems.OfType<EditableRow>().ToList();
        if (rows.Count == 0 && _currentRow is not null)
        {
            rows.Add(_currentRow);
        }

        foreach (var row in rows)
        {
            if (_currentColumnIndex >= 0 && _currentColumnIndex < row.Cells.Count)
            {
                row[_currentColumnIndex] = (version7 ? Guid.CreateVersion7() : Guid.NewGuid()).ToString();
            }
        }
    }

    // Same selection-or-whole-result source as "Export…", straight to the clipboard instead of a file.
    private async Task CopyResultAsync(ExportFormat format)
    {
        if (_viewModel is null || _resultsGrid is null)
        {
            return;
        }

        var selected = _resultsGrid.SelectedItems.OfType<EditableRow>().ToList();
        var text = _viewModel.BuildExportText(format, selected.Count > 0 ? selected : null);
        if (text.Length > 0)
        {
            // The HTML copy goes on the clipboard as HTML too, so pasting into mail or a document gives a
            // table instead of the markup. The markup stays the plain-text form for text-only targets.
            await CopyFeedback.CopyAsync(
                this,
                text,
                _viewModel.Loc["CopiedToClipboard"],
                format == ExportFormat.Html ? text : null);
        }
    }

    // Enter in a per-column filter box applies immediately, same as the free-text WHERE box's Apply
    // button being the editor's IsDefault — no separate auto-apply/debounce logic needed.
    private void OnColumnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _viewModel?.ApplyFilterCommand.Execute(null);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentViewModel.Editable))
        {
            RebuildResultColumns();
        }
        else if (e.PropertyName == nameof(DocumentViewModel.Sql))
        {
            PushSqlToEditor(tabSwitched: false);
        }
        else if (e.PropertyName == nameof(DocumentViewModel.ViewerContext))
        {
            RebuildViewerControl();
        }
    }

    // Mounts the selected viewer's control (SE-75), or clears the host when the grid is showing. Building
    // the control is the plugin's job and the one place its code runs on our UI thread outside its own
    // event handlers, so a viewer that throws here loses its slot instead of taking the tab down.
    private void RebuildViewerControl()
    {
        if (this.FindControl<ContentControl>("ViewerHost") is not { } host)
        {
            return;
        }

        var context = _viewModel?.ViewerContext;
        var plugin = _viewModel?.SelectedView?.Plugin;
        if (context is null || plugin is null)
        {
            host.Content = null;
            return;
        }

        try
        {
            host.Content = plugin.CreateView(context);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[viewer] {plugin.Id}: CreateView threw — {ex.Message}");
            host.Content = new TextBlock
            {
                Text = ex.Message,
                Margin = new Thickness(12),
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            _viewModel!.SelectedView = _viewModel.AvailableViews.FirstOrDefault(v => v.IsGrid);
        }
    }

    // A tab switch loads a different document, so it resets the undo stack (Text =) even while linked.
    private void PushSqlToEditor(bool tabSwitched)
    {
        if (_syncingSql || _sqlEditor is null || _viewModel is null || _sqlEditor.Text == _viewModel.Sql)
        {
            return;
        }

        _syncingSql = true;
        if (_viewModel.IsSqlLinked && !tabSwitched)
        {
            ApplyLinkedSql(_sqlEditor.Document, _viewModel.Sql);
        }
        else
        {
            _sqlEditor.Text = _viewModel.Sql;
        }

        _syncingSql = false;
    }

    // A pane's write is a Replace, not Text = (which clears the undo stack), and a quick burst of writes
    // shares one undo step so a single Ctrl+Z takes it back.
    private void ApplyLinkedSql(AvaloniaEdit.Document.TextDocument document, string sql)
    {
        var now = DateTimeOffset.UtcNow;
        var continues = LinkedSqlUndoMerge.ContinuesGroup(_lastLinkedWrite, now);
        _lastLinkedWrite = now;
        if (continues)
        {
            document.UndoStack.StartContinuedUndoGroup();
        }

        document.Replace(0, document.TextLength, sql);
        if (continues)
        {
            document.UndoStack.EndUndoGroup();
        }
    }

    private void OnEditorTextChanged(object? sender, EventArgs e)
    {
        if (_syncingSql || _sqlEditor is null || _viewModel is null)
        {
            return;
        }

        _syncingSql = true;
        _viewModel.Sql = _sqlEditor.Text;
        _syncingSql = false;
    }

    // Kept in sync so "Run"/"Run at cursor"/"Explain" know what text to act on without the VM reaching
    // back into AvaloniaEdit (Notes: VM stays free of the editor's document type).
    private void OnCaretPositionChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null && _sqlEditor is not null)
        {
            _viewModel.CaretOffset = _sqlEditor.CaretOffset;
        }
    }

    private void OnEditorSelectionChanged(object? sender, EventArgs e)
    {
        if (_viewModel is not null && _sqlEditor is not null)
        {
            _viewModel.SelectionText = _sqlEditor.SelectedText ?? string.Empty;
        }
    }

    // Auto-trigger completion right after typing "." — the common alias.column moment.
    private void OnSqlTextEntered(object? sender, TextInputEventArgs e)
    {
        if (e.Text == ".")
        {
            OpenCompletion();
        }
    }

    private void ApplyEditorSyntaxTheme()
    {
        if (_sqlEditor?.SyntaxHighlighting is { } definition)
        {
            SqlSyntaxTheme.Apply(definition, ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark);
        }
    }

    // Ctrl+Space explicitly requests completion anywhere in the query; the line-comment toggle is
    // resolved live from the user's keymap (default Ctrl+/) so it honours a rebind from Settings.
    // While a pane owns the SQL, undo/redo would rewrite it as if the user typed; after Edit as SQL they work.
    private void OnSqlEditorPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel is { IsSqlLinked: true }
            && (AvaloniaEdit.ApplicationCommands.Undo.Gesture?.Matches(e) == true
                || AvaloniaEdit.ApplicationCommands.Redo.Gesture?.Matches(e) == true))
        {
            e.Handled = true;
        }
    }

    private void OnSqlEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.Control)
        {
            OpenCompletion();
            e.Handled = true;
        }
        else if (MatchesShortcut(e, ShortcutCatalog.Ids.ToggleComment, Key.OemQuestion, KeyModifiers.Control))
        {
            ToggleLineComment();
            e.Handled = true;
        }
        else if (MatchesShortcut(e, ShortcutCatalog.Ids.ZoomIn, Key.OemPlus, KeyModifiers.Control))
        {
            _sqlEditor!.FontSize = Math.Min(_sqlEditor.FontSize + 1, 32);
            _viewModel?.PersistEditorFontSize(_sqlEditor.FontSize);
            e.Handled = true;
        }
        else if (MatchesShortcut(e, ShortcutCatalog.Ids.ZoomOut, Key.OemMinus, KeyModifiers.Control))
        {
            _sqlEditor!.FontSize = Math.Max(_sqlEditor.FontSize - 1, 8);
            _viewModel?.PersistEditorFontSize(_sqlEditor.FontSize);
            e.Handled = true;
        }
    }

    // Default Ctrl+OemQuestion (Ctrl+/); falls back to that when no keymap is available (e.g. previewer)
    // or the persisted gesture is malformed.
    // Resolve an editor-scoped shortcut from the live keymap (so it honours rebinds from Settings ▸
    // Keyboard), falling back to a fixed default only when the keymap isn't available yet.
    private static bool MatchesShortcut(KeyEventArgs e, string commandId, Key fallbackKey, KeyModifiers fallbackMods)
    {
        var gesture = KeymapService.Current?.Resolve(commandId);
        if (gesture is { Length: > 0 })
        {
            try
            {
                return KeyGesture.Parse(gesture).Matches(e);
            }
            catch (Exception)
            {
                // Fall through to the default below.
            }
        }

        return e.Key == fallbackKey && e.KeyModifiers == fallbackMods;
    }

    // Comment or uncomment the selected lines (or the caret line) with "-- ", DataGrip/VS Code style.
    // If every non-blank line in range is already commented, it uncomments; otherwise it comments all.
    private void ToggleLineComment()
    {
        if (_sqlEditor is null or { IsReadOnly: true })
        {
            return;
        }

        var doc = _sqlEditor.Document;
        var selection = _sqlEditor.TextArea.Selection;
        int firstLine, lastLine;
        if (!selection.IsEmpty && selection.SurroundingSegment is { } segment)
        {
            firstLine = doc.GetLineByOffset(segment.Offset).LineNumber;
            lastLine = doc.GetLineByOffset(segment.EndOffset).LineNumber;
        }
        else
        {
            firstLine = lastLine = _sqlEditor.TextArea.Caret.Line;
        }

        var allCommented = true;
        for (var n = firstLine; n <= lastLine; n++)
        {
            var line = doc.GetLineByNumber(n);
            var content = doc.GetText(line.Offset, line.Length).TrimStart();
            if (content.Length > 0 && !content.StartsWith("--", StringComparison.Ordinal))
            {
                allCommented = false;
                break;
            }
        }

        doc.BeginUpdate();
        try
        {
            for (var n = firstLine; n <= lastLine; n++)
            {
                var line = doc.GetLineByNumber(n);
                var lineText = doc.GetText(line.Offset, line.Length);
                if (lineText.Trim().Length == 0)
                {
                    continue; // leave blank lines untouched
                }

                if (allCommented)
                {
                    var dashes = lineText.IndexOf("--", StringComparison.Ordinal);
                    var remove = dashes + 2 < lineText.Length && lineText[dashes + 2] == ' ' ? 3 : 2;
                    doc.Remove(line.Offset + dashes, remove);
                }
                else
                {
                    var indent = lineText.Length - lineText.TrimStart().Length;
                    doc.Insert(line.Offset + indent, "-- ");
                }
            }
        }
        finally
        {
            doc.EndUpdate();
        }
    }

    // Schema-aware completion (1.3): the VM ranks tables/columns/keywords for the current caret
    // context (Core/Completion/SqlCompletionProvider), this just renders them in AvaloniaEdit's
    // built-in popup and lets it handle the replacement on accept.
    private void OpenCompletion()
    {
        if (_viewModel is not { IsQueryMode: true } || _sqlEditor is null or { IsReadOnly: true })
        {
            return;
        }

        var result = _viewModel.GetCompletions(_sqlEditor.Text, _sqlEditor.CaretOffset);
        if (result.Items.Count == 0)
        {
            return;
        }

        _completionWindow = new CompletionWindow(_sqlEditor.TextArea) { StartOffset = result.ReplaceStart };
        foreach (var item in result.Items)
        {
            _completionWindow.CompletionList.CompletionData.Add(new SqlCompletionData(item));
        }

        _completionWindow.Show();
        _completionWindow.Closed += (_, _) => _completionWindow = null;
    }

    // Arbitrary result sets need dynamic columns; each cell binds two-way to its EditableCell.Value,
    // over a background that lights up while the cell is modified-unsaved.
    private void RebuildResultColumns()
    {
        var grid = this.FindControl<DataGrid>("ResultsGrid");
        if (grid is null)
        {
            return;
        }

        var editable = _viewModel?.Editable;
        if (editable is null)
        {
            grid.Columns.Clear();
            grid.ItemsSource = null;
            _currentColumnIndex = 0;
            _currentRow = null;
            return;
        }

        var browse = _viewModel!.IsBrowseMode;
        var monitor = _viewModel.IsMonitorMode;

        // Header text and sortability per column, resolved once: the headers double as the "did the shape
        // change?" fingerprint below.
        var headers = new string[editable.Columns.Count];
        var sortables = new bool[editable.Columns.Count];
        for (var i = 0; i < editable.Columns.Count; i++)
        {
            var column = editable.Columns[i];
            var baseName = column.BaseColumn ?? column.Name;
            // Browse sorts on the base column (server-side); monitor sorts any column by its display name
            // (client-side). Both drive the same header-arrow + Tag path below.
            sortables[i] = (browse && column.BaseColumn is not null) || monitor;

            // Show the active sort direction with an arrow in the header (the built-in sort glyph is
            // bypassed since we sort server-side).
            var arrow = sortables[i] && _viewModel.SortColumn == baseName
                ? _viewModel.SortDescending ? " ▼" : " ▲"
                : string.Empty;
            headers[i] = column.Name + arrow;
        }

        // A monitor tab lands here every auto-refresh (5s) with the exact same columns. Clearing and
        // re-adding them is the destructive part — it tears the grid's columns down under whatever the
        // user is doing (the same hazard OnGridSorting already defers around) and drops the column widths
        // with it. Unchanged shape → keep the columns and swap only the rows. The sort arrow rides in the
        // header, so a re-sort still counts as a change and rebuilds.
        if (!ColumnsUnchanged(grid, editable, headers, sortables))
        {
            grid.Columns.Clear();
            for (var i = 0; i < editable.Columns.Count; i++)
            {
                var column = editable.Columns[i];
                // Resolve the column's action-capability once here (cheap, by name) rather than per cell.
                var mayHaveActions = _viewModel.ColumnMayHaveCellActions(column.Name);
                var gridColumn = new DataGridTemplateColumn
                {
                    Header = headers[i],
                    IsReadOnly = column.IsReadOnly,
                    CanUserSort = sortables[i],
                    CellTemplate = BuildCellTemplate(i, mayHaveActions),
                    CellEditingTemplate = column.IsReadOnly ? null : BuildCellEditingTemplate(i, column)
                };

                // The Tag carries the base column name the server-side ORDER BY needs.
                if (sortables[i])
                {
                    gridColumn.Tag = column.BaseColumn ?? column.Name;
                }

                grid.Columns.Add(gridColumn);
            }
        }

        grid.ItemsSource = editable.Rows;

        // Fresh rows: forget the previously tracked cell — it points into the snapshot we just replaced,
        // and the row actions (Kill/Cancel on a monitor row) act on whatever it holds.
        _currentColumnIndex = 0;
        _currentRow = null;
    }

    // The grid already shows this shape when the count, headers, read-only flags and sortability all line
    // up. The cell templates bind by index and resolve their action-capability from the column name, both
    // pinned down by the header (which carries the sort arrow too). Sortability needs its own check: the
    // same column names can arrive sortable in a browse tab and not sortable in a query one, and a stale
    // CanUserSort would leave a header clickable that OnGridSorting no longer handles.
    private static bool ColumnsUnchanged(DataGrid grid, EditableResultSet editable, string[] headers, bool[] sortables)
    {
        if (grid.Columns.Count != headers.Length)
        {
            return false;
        }

        for (var i = 0; i < headers.Length; i++)
        {
            if (grid.Columns[i].Header as string != headers[i]
                || grid.Columns[i].IsReadOnly != editable.Columns[i].IsReadOnly
                || grid.Columns[i].CanUserSort != sortables[i])
            {
                return false;
            }
        }

        return true;
    }

    // Per-row template: a cell the provider marks actionable (ICustomCellActionUi — e.g. MSSQL's
    // blocking_session_id > 0) renders as a clickable link; every other cell is the plain value.
    // <paramref name="mayHaveActions"/> is the provider's cheap, value-independent column pre-filter,
    // resolved ONCE per column in SetGridColumns — a column that can never carry an action skips the
    // per-cell HasCellAction call entirely, so the scroll/render hot path pays no provider lookup or
    // context allocation on the vast majority of cells (the fix for sluggish large-grid scrolling).
    private IDataTemplate BuildCellTemplate(int index, bool mayHaveActions) =>
        new FuncDataTemplate<EditableRow>((row, _) =>
            mayHaveActions && row is not null && _viewModel?.HasCellAction(index, row) == true
                ? BuildActionCell(index)
                : BuildTextCell(index));

    private static Control BuildTextCell(int index)
    {
        var text = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 12, 0)
        };
        // NULL shows as a faded "NULL" marker so it can't be confused with an empty string.
        text.Bind(TextBlock.TextProperty, new Binding($"Cells[{index}].Value") { Converter = NullCellTextConverter.Instance });
        text.Bind(Visual.OpacityProperty, new Binding($"Cells[{index}].Value") { Converter = NullCellOpacityConverter.Instance });

        var border = new Border { Child = text };
        border.Bind(Border.BackgroundProperty, new Binding($"Cells[{index}].IsModified")
        {
            Converter = ModifiedCellBrushConverter.Instance
        });

        return border;
    }

    private Control BuildActionCell(int index)
    {
        var text = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextDecorations = TextDecorations.Underline
        };
        text.Bind(TextBlock.TextProperty, new Binding($"Cells[{index}].Value") { Converter = NullCellTextConverter.Instance });
        text[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("SEAccentBrush");

        var button = new Button
        {
            Tag = index,
            Content = text,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Stretch
        };
        button.Click += OnCellActionClick;
        return button;
    }

    // The editor matches the column's type (SE-30): a checkbox for booleans, a date picker for dates,
    // a text box for everything else. Every editor writes through EditableCell, so SE-29's rule — an
    // empty editor over a NULL cell leaves the NULL alone — holds for all of them.
    private static IDataTemplate BuildCellEditingTemplate(int index, ResultColumn column)
    {
        var type = Nullable.GetUnderlyingType(column.ClrType) ?? column.ClrType;

        if (type == typeof(bool))
        {
            return BuildBoolEditingTemplate(index, column.AllowDbNull);
        }

        if (type == typeof(DateTime) || type == typeof(DateTimeOffset))
        {
            return BuildDateEditingTemplate(index);
        }

        return new FuncDataTemplate<EditableRow>((_, _) =>
        {
            var box = new TextBox
            {
                BorderThickness = new Thickness(0),
                VerticalContentAlignment = VerticalAlignment.Center
            };
            // EditText, not Value: it keeps a NULL cell NULL when the editor hands back empty text, so
            // tabbing through a NULL can't quietly turn it into an empty string (SE-29).
            box.Bind(TextBox.TextProperty, new Binding($"Cells[{index}].EditText") { Mode = BindingMode.TwoWay });
            return box;
        });
    }

    private static IDataTemplate BuildBoolEditingTemplate(int index, bool nullable) =>
        new FuncDataTemplate<EditableRow>((_, _) =>
        {
            // A checkbox has two states, a nullable boolean has three. Only a column that accepts NULL
            // gets the indeterminate state, so a NOT NULL column can't be left in a state it can't store.
            var box = new CheckBox
            {
                IsThreeState = nullable,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            box.Bind(CheckBox.IsCheckedProperty, new Binding($"Cells[{index}].BoolValue")
            {
                Mode = BindingMode.TwoWay
            });
            return box;
        });

    // Our own date editor rather than CalendarDatePicker. That control renders the machine's short date
    // format — "3/4/2026" is two different days depending on where you are — and Avalonia 12.0.5 offers no
    // way to pin it to ISO: CalendarDatePickerFormat has a Custom member, but there is no format-string
    // property to go with it. So: an ISO text box you can type in or clear, with a calendar button beside
    // it. Both halves bind to the same cell, so they stay in step, and clearing the text is NULL.
    private static IDataTemplate BuildDateEditingTemplate(int index) =>
        new FuncDataTemplate<EditableRow>((row, _) =>
        {
            var box = new TextBox
            {
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(8, 0, 0, 0)
            };
            box.Bind(TextBox.TextProperty, new Binding($"Cells[{index}].DateText") { Mode = BindingMode.TwoWay });

            var calendar = new Calendar
            {
                // A flyout's content is not a child of the cell, so it does not inherit the row as its
                // DataContext — without this the bindings below silently find nothing and the calendar
                // opens on today instead of the cell's date.
                DataContext = row,
                Margin = new Thickness(0, 0, 0, 8)
            };
            calendar.Bind(Calendar.SelectedDateProperty, new Binding($"Cells[{index}].DateValue")
            {
                Mode = BindingMode.TwoWay
            });

            var glyph = new Avalonia.Controls.Shapes.Path
            {
                Width = 12,
                Height = 12,
                Stretch = Stretch.Uniform,
                Data = Icons.ChevronDown,
                StrokeThickness = 2
            };
            glyph[!Avalonia.Controls.Shapes.Shape.StrokeProperty] =
                new DynamicResourceExtension("SETextSecondaryBrush");

            // The time half: a calendar picks a date and nothing else, so a timestamp column needs its own
            // field or the time is only reachable by typing it into the ISO box.
            var timeBox = new TextBox
            {
                DataContext = row,
                Width = 90,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(8, 4)
            };
            timeBox.Bind(TextBox.TextProperty, new Binding($"Cells[{index}].TimeText") { Mode = BindingMode.TwoWay });

            var timeLabel = new TextBlock
            {
                Text = "Time",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                [!TextBlock.ForegroundProperty] = new DynamicResourceExtension("SETextSecondaryBrush")
            };

            var timeRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { timeLabel, timeBox }
            };

            // Fluent floors the calendar's layout at its touch metrics (294 wide, a 290-high month grid)
            // from inside the control template, where Template priority puts it out of a stylesheet's
            // reach — so smaller cells would only buy a band of dead space, not a smaller calendar. A
            // layout transform is the lever that is left: it scales the measured layout, so the flyout
            // lands at a size that suits a grid cell, and the text stays vector-crisp (SE-201).
            var scaledCalendar = new LayoutTransformControl
            {
                LayoutTransform = new ScaleTransform(0.85, 0.85),
                Child = calendar
            };

            var flyoutContent = new Border
            {
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10),
                [!Border.BackgroundProperty] = new DynamicResourceExtension("SEPanelBgBrush"),
                [!Border.BorderBrushProperty] = new DynamicResourceExtension("SEHairlineBrush"),
                Child = new StackPanel { Children = { scaledCalendar, timeRow } }
            };

            var button = new Button
            {
                Content = glyph,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(6, 0),
                VerticalAlignment = VerticalAlignment.Stretch,
                Cursor = new Cursor(StandardCursorType.Hand),
                Flyout = new Flyout
                {
                    Content = flyoutContent,
                    Placement = PlacementMode.BottomEdgeAlignedLeft,
                    ShowMode = FlyoutShowMode.Standard
                }
            };

            // Open on the cell's month rather than the current one — and re-read it every time, since the
            // value may have changed since the template was built.
            if (button.Flyout is Flyout flyout)
            {
                flyout.Opening += (_, _) =>
                    calendar.DisplayDate = row.Cells[index].DateValue ?? DateTime.Today;
            }

            var panel = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(button, Dock.Right);
            panel.Children.Add(button);
            panel.Children.Add(box);
            return panel;
        });
}
