using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using WebAutomater.Gui.ViewModels;

namespace WebAutomater.Gui.Views;

public partial class DocumentsView : UserControl
{
    private const double ZoomStep = 1.2;

    private const double DragThreshold = 6;

    private DocumentsViewModel? _highlightSource;

    // Sürükle-bırak: basılan satır, sürüklenen öğe, üzerinde durulan klasör.
    private FileNode? _pressedNode;
    private Point _pressPoint;
    private FileNode? _draggedNode;
    private FileNode? _dropHighlight;
    private FileNode? _hoverFolder;
    private readonly DispatcherTimer _hoverExpandTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };

    public DocumentsView()
    {
        InitializeComponent();

        Pages.CurrentPageChanged += page => PageBox.Text = page > 0 ? page.ToString() : "";
        Pages.PropertyChanged += (_, e) =>
        {
            if (e.Property == PdfPagesView.DocumentProperty)
                PageTotal.Text = Pages.Document is { } doc ? $"/ {doc.PageCount}" : "";
        };

        PrevPage.Click += (_, _) => Pages.ScrollToPage(Pages.CurrentPage - 1);
        NextPage.Click += (_, _) => Pages.ScrollToPage(Pages.CurrentPage + 1);
        ZoomIn.Click += (_, _) => Pages.ZoomBy(ZoomStep);
        ZoomOut.Click += (_, _) => Pages.ZoomBy(1 / ZoomStep);
        PageBox.KeyDown += OnPageBoxKeyDown;
        CopyText.Click += async (_, _) => await CopyDocumentTextAsync();

        Identifiers.KeyDown += OnIdentifiersKeyDown;
        Identifiers.DoubleTapped += OnIdentifierDoubleTapped;
        Identifiers.SelectionChanged += (_, _) =>
            ViewModel?.SetSelectedIdentifiers(Identifiers.SelectedItems?.OfType<IdentifierRow>() ?? []);

        Tree.KeyDown += OnTreeKeyDown;
        Tree.DoubleTapped += OnTreeDoubleTapped;

        Tree.AddHandler(PointerPressedEvent, OnTreePointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Tree.AddHandler(PointerMovedEvent, OnTreePointerMoved, RoutingStrategies.Tunnel, handledEventsToo: true);
        Tree.AddHandler(PointerReleasedEvent, (_, _) => _pressedNode = null, RoutingStrategies.Tunnel, handledEventsToo: true);
        Tree.AddHandler(DragDrop.DragOverEvent, OnTreeDragOver);
        Tree.AddHandler(DragDrop.DragLeaveEvent, (_, _) => SetDropHighlight(null, rootTarget: false, hint: null, valid: true));
        Tree.AddHandler(DragDrop.DropEvent, OnTreeDrop);
        _hoverExpandTimer.Tick += OnHoverExpandTick;

        if (NewFolderButton.Flyout is { } newFolderFlyout)
        {
            newFolderFlyout.Opened += (_, _) =>
            {
                ViewModel?.PrepareNewFolder();
                Dispatcher.UIThread.Post(() =>
                {
                    NewFolderBox.Focus();
                    NewFolderBox.SelectAll();
                }, DispatcherPriority.Background);
            };
        }

        CreateFolderButton.Click += async (_, _) => await CreateFolderAsync();
        NewFolderBox.KeyDown += async (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await CreateFolderAsync();
            }
        };
        ResetFieldsConfirm.Click += (_, _) => ResetFieldsButton.Flyout?.Hide();

        CollapseExcel.Click += (_, _) => SetExcelPanelOpen(false);
        ExpandExcel.Click += (_, _) => SetExcelPanelOpen(true);
        ExcelStrip.Tapped += (_, _) => SetExcelPanelOpen(true);
        ExcelSplitter.DragStarted += OnExcelSplitterDragStarted;
        ExcelSplitter.DragCompleted += OnExcelSplitterDragCompleted;
        AnalysisSplitter.DragCompleted += (_, _) =>
        {
            if (ViewModel is { } vm && WorkGrid.ColumnDefinitions[4].ActualWidth > 0)
                vm.AnalysisPanelWidth = Math.Round(WorkGrid.ColumnDefinitions[4].ActualWidth);
        };
    }

    // ---------- Analiz paneli: PDF'in yanında; açılınca Excel paneli kapanır ----------

    private const double AnalysisMinWidth = 240;

    private AnalysisSettingsWindow? _analysisSettingsWindow;

    private void ApplyAnalysisPanel()
    {
        if (WorkGrid is null)
            return;
        var open = ViewModel?.IsAnalysisPanelOpen ?? false;
        var column = WorkGrid.ColumnDefinitions[4];
        if (open)
        {
            column.MinWidth = AnalysisMinWidth;
            column.Width = new GridLength(Math.Max(ViewModel?.AnalysisPanelWidth ?? DocumentsViewModel.DefaultAnalysisPanelWidth, AnalysisMinWidth));
        }
        else
        {
            column.MinWidth = 0;
            column.Width = new GridLength(0);
        }

        WorkGrid.ColumnDefinitions[3].Width = new GridLength(open ? 5 : 0);
        AnalysisPanel.IsVisible = open;
        AnalysisSplitter.IsVisible = open;
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentsViewModel.IsAnalysisPanelOpen))
            ApplyAnalysisPanel();
        else if (e.PropertyName == nameof(DocumentsViewModel.IsExcelPanelOpen))
            ApplyExcelPanel();
    }

    private void ShowAnalysisSettings()
    {
        if (ViewModel is not { } vm)
            return;
        if (_analysisSettingsWindow is { } open)
        {
            open.Activate();
            return;
        }

        var window = _analysisSettingsWindow = new AnalysisSettingsWindow { DataContext = vm.AnalysisSettings };
        window.Closed += (_, _) => _analysisSettingsWindow = null;
        if (TopLevel.GetTopLevel(this) is Window owner)
            window.Show(owner);
        else
            window.Show();
    }

    // ---------- Excel paneli: aç/kapat, genişlik ----------

    private const double ExcelMinWidth = 220;
    private const double ExcelMaxWidth = 720;

    private void SetExcelPanelOpen(bool open)
    {
        if (ViewModel is { } vm)
            vm.IsExcelPanelOpen = open;
        ApplyExcelPanel();
    }

    private void ApplyExcelPanel()
    {
        if (RootGrid is null)
            return;
        var open = ViewModel?.IsExcelPanelOpen ?? true;
        var width = ViewModel?.ExcelPanelWidth ?? DocumentsViewModel.DefaultExcelPanelWidth;
        var column = RootGrid.ColumnDefinitions[2];
        if (open)
        {
            column.MinWidth = ExcelMinWidth;
            column.MaxWidth = ExcelMaxWidth;
            column.Width = new GridLength(Math.Clamp(width, ExcelMinWidth, ExcelMaxWidth));
        }
        else
        {
            column.MinWidth = 0;
            column.Width = GridLength.Auto;
        }

        RootGrid.ColumnDefinitions[1].Width = new GridLength(open ? 5 : 0);
        ExcelPanel.IsVisible = open;
        ExcelSplitter.IsVisible = open;
        ExcelStrip.IsVisible = !open;
    }

    private void OnExcelSplitterDragStarted(object? sender, VectorEventArgs e)
    {
        // Excel paneli büyürken soldaki paneller ezilmesin: PDF alanı en dar haline inince ayraç durur.
        var work = WorkGrid.ColumnDefinitions;
        RootGrid.ColumnDefinitions[0].MinWidth = work.Select((c, i) => i == 2 ? c.MinWidth : c.ActualWidth).Sum();
    }

    private void OnExcelSplitterDragCompleted(object? sender, VectorEventArgs e)
    {
        // Pencere daraltıldığında eski davranış sürsün: sınır yalnızca sürükleme sırasında geçerli.
        RootGrid.ColumnDefinitions[0].MinWidth = 0;
        if (ViewModel is { } vm && RootGrid.ColumnDefinitions[2].ActualWidth > 0)
            vm.ExcelPanelWidth = Math.Round(RootGrid.ColumnDefinitions[2].ActualWidth);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_highlightSource is not null)
        {
            _highlightSource.HighlightsChanged -= Pages.InvalidateVisual;
            _highlightSource.PropertyChanged -= OnViewModelPropertyChanged;
        }

        _highlightSource = ViewModel;
        ApplyExcelPanel();
        ApplyAnalysisPanel();
        if (_highlightSource is not null)
        {
            _highlightSource.HighlightsChanged += Pages.InvalidateVisual;
            _highlightSource.PropertyChanged += OnViewModelPropertyChanged;
            _highlightSource.ShowAnalysisSettings = ShowAnalysisSettings;
            _highlightSource.ConfirmGrouping = ConfirmGroupingAsync;
            _highlightSource.AskAnalyzeMode = AskAnalyzeModeAsync;
            _highlightSource.ShowQueryResults = ShowQueryResults;
        }
    }

    /// <summary>Sonuç penceresi pencere sahibine bağlı açılır ama engellemez; birden çok sorgu yan yana açık kalabilir.</summary>
    private void ShowQueryResults(QueryRunViewModel run)
    {
        var window = new QueryResultsWindow { DataContext = run };
        if (TopLevel.GetTopLevel(this) is Window owner)
            window.Show(owner);
        else
            window.Show();
    }

    private async Task<bool> ConfirmGroupingAsync(GroupingPreviewViewModel preview)
    {
        var window = new GroupingPreviewWindow { DataContext = preview };
        if (TopLevel.GetTopLevel(this) is Window owner)
            return await window.ShowDialog<bool>(owner);
        var closed = new TaskCompletionSource<bool>();
        window.Closed += (_, _) => closed.TrySetResult(false);
        window.Show();
        return await closed.Task;
    }

    private async Task<AnalyzeMode?> AskAnalyzeModeAsync(int previousCount)
    {
        var window = new AnalyzeModeWindow(previousCount);
        if (TopLevel.GetTopLevel(this) is Window owner)
            return await window.ShowDialog<AnalyzeMode?>(owner);
        var closed = new TaskCompletionSource<AnalyzeMode?>();
        window.Closed += (_, _) => closed.TrySetResult(null);
        window.Show();
        return await closed.Task;
    }

    private DocumentsViewModel? ViewModel => DataContext as DocumentsViewModel;

    private async Task CopyDocumentTextAsync()
    {
        try
        {
            CopyText.IsEnabled = false;
            var count = await Pages.CopyTextAsync();
            CopyText.Content = count > 0 ? "Kopyalandı ✓" : "Yazı yok";
        }
        catch (Exception ex)
        {
            AppErrors.Report("Belge Tarama", "Metin kopyalanamadı.", ex);
            CopyText.Content = "Kopyalanamadı";
        }
        finally
        {
            CopyText.IsEnabled = true;
        }

        DispatcherTimer.RunOnce(() => CopyText.Content = "Metni kopyala", TimeSpan.FromSeconds(1.5));
    }

    private void OnPageBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        if (int.TryParse(PageBox.Text, out var page))
            Pages.ScrollToPage(page);
        else
            PageBox.Text = Pages.CurrentPage.ToString();
        e.Handled = true;
    }

    private async void OnIdentifiersKeyDown(object? sender, KeyEventArgs e)
    {
        try
        {
            if (e.Key != Key.C || (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) == 0 || ViewModel is not { } vm)
                return;
            e.Handled = true;
            // Listedeki sıra korunsun; seçim sırası değil.
            var selected = vm.VisibleRows.Where(r => Identifiers.SelectedItems?.Contains(r) == true).ToList();
            await vm.CopyRowsAsync(selected);
        }
        catch (Exception ex)
        {
            AppErrors.Report("Belge Tarama", "İşlem sırasında hata oluştu.", ex);
        }
    }

    private async void OnIdentifierDoubleTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            if (Identifiers.SelectedItem is not IdentifierRow row || ViewModel is not { } vm)
                return;
            var alreadyOpen = vm.Document is { } doc && FileOps.SamePath(doc.Path, row.FirstFile);
            if (!await vm.ShowFileAsync(row.FirstFile))
                return;
            if (!alreadyOpen)
                // Yeni belgenin sayfa düzeni bir sonraki yerleşimde hesaplanır; kaydırmayı ondan sonra yap.
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            Pages.ScrollToPage(row.FirstPage);
        }
        catch (Exception ex)
        {
            AppErrors.Report("Belge Tarama", "İşlem sırasında hata oluştu.", ex);
        }
    }

    /// <summary>Tarih alanında takvimden gün seçilince açılır pencereyi kapatır.</summary>
    private void OnFieldCalendarDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is not Calendar calendar || calendar.FindLogicalAncestorOfType<Popup>() is not { } popup)
            return;
        if (popup.PlacementTarget is Button { Flyout: { } flyout })
            flyout.Hide();
        else
            popup.IsOpen = false;
    }

    private async Task CreateFolderAsync()
    {
        if (ViewModel is { } vm && await vm.CreateFolderAsync())
            NewFolderButton.Flyout?.Hide();
    }

    // ---------- Sürükleyerek taşıma ----------

    private static FileNode? NodeAt(object? source) =>
        (source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext as FileNode;

    private void OnTreePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _pressedNode = null;
        if (!e.GetCurrentPoint(Tree).Properties.IsLeftButtonPressed)
            return;
        // Oka basmak sürükleme başlatmasın.
        if (e.Source is Control source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
            return;
        _pressedNode = NodeAt(e.Source);
        _pressPoint = e.GetPosition(Tree);
    }

    private async void OnTreePointerMoved(object? sender, PointerEventArgs e)
    {
        try
        {
            if (_pressedNode is not { } node || !e.GetCurrentPoint(Tree).Properties.IsLeftButtonPressed)
                return;
            var delta = e.GetPosition(Tree) - _pressPoint;
            if (Math.Abs(delta.X) < DragThreshold && Math.Abs(delta.Y) < DragThreshold)
                return;

            _pressedNode = null;
            _draggedNode = node;
            try
            {
                var data = new DataTransfer();
                data.Add(DataTransferItem.CreateText(node.FullPath));
                await DragDrop.DoDragDropAsync(e, data, DragDropEffects.Move);
            }
            finally
            {
                _draggedNode = null;
                SetDropHighlight(null, rootTarget: false, hint: null, valid: true);
                StopHoverExpand();
            }
        }
        catch (Exception ex)
        {
            AppErrors.Report("Belge Tarama", "İşlem sırasında hata oluştu.", ex);
        }
    }

    private void OnTreeDragOver(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_draggedNode is not { } dragged || ViewModel is not { } vm)
        {
            // Yalnızca ağacın kendi öğeleri taşınabilir.
            e.DragEffects = DragDropEffects.None;
            return;
        }

        var target = NodeAt(e.Source);
        var folder = vm.DropFolderFor(target);
        var ok = vm.CanMove(dragged, folder);
        e.DragEffects = ok ? DragDropEffects.Move : DragDropEffects.None;

        // Hedef klasörün satırını vurgula (dosyanın üzerindeyse onun klasörünü).
        var folderNode = target is { IsDirectory: true } ? target
            : vm.Nodes.FirstOrDefault(n => n.IsDirectory && FileOps.SamePath(n.FullPath, folder));
        var folderName = folder is null ? "" : FileOps.SamePath(folder, vm.RootFolder)
            ? $"ana klasör ({Path.GetFileName(Path.TrimEndingDirectorySeparator(folder))})"
            : $"\"{Path.GetFileName(folder)}\"";
        var hint = ok
            ? $"→ {folderName} klasörüne taşınacak"
            : ReferenceEquals(target, dragged) ? "Bırakmak için bir klasörün üzerine gelin"
            : dragged.IsDirectory && folder is not null && FileOps.IsInside(folder, dragged.FullPath) ? "Klasör kendi içine taşınamaz"
            : $"Zaten {folderName} klasöründe";
        SetDropHighlight(ok ? folderNode : null, rootTarget: ok && folderNode is null, hint, ok);

        // Kapalı bir klasörün üzerinde biraz beklenirse açılır.
        if (target is { IsDirectory: true, IsExpanded: false, CanExpand: true } && !ReferenceEquals(target, dragged))
        {
            if (!ReferenceEquals(_hoverFolder, target))
            {
                _hoverFolder = target;
                _hoverExpandTimer.Stop();
                _hoverExpandTimer.Start();
            }
        }
        else
        {
            StopHoverExpand();
        }
    }

    private async void OnHoverExpandTick(object? sender, EventArgs e)
    {
        try
        {
            var folder = _hoverFolder;
            StopHoverExpand();
            if (folder is not null && _draggedNode is not null && ViewModel is { } vm)
                await vm.ExpandAsync(folder);
        }
        catch (Exception ex)
        {
            AppErrors.Report("Belge Tarama", "İşlem sırasında hata oluştu.", ex);
        }
    }

    private void StopHoverExpand()
    {
        _hoverExpandTimer.Stop();
        _hoverFolder = null;
    }

    private async void OnTreeDrop(object? sender, DragEventArgs e)
    {
        try
        {
            e.Handled = true;
            var dragged = _draggedNode;
            SetDropHighlight(null, rootTarget: false, hint: null, valid: true);
            StopHoverExpand();
            if (dragged is null || ViewModel is not { } vm)
                return;
            var folder = vm.DropFolderFor(NodeAt(e.Source));
            if (folder is not null && vm.CanMove(dragged, folder))
            {
                e.DragEffects = DragDropEffects.Move;
                await vm.MoveAsync(dragged, folder);
            }
            else
            {
                e.DragEffects = DragDropEffects.None;
            }
        }
        catch (Exception ex)
        {
            AppErrors.Report("Belge Tarama", "İşlem sırasında hata oluştu.", ex);
        }
    }

    private void SetDropHighlight(FileNode? node, bool rootTarget, string? hint, bool valid)
    {
        DropHint.Text = hint;
        DropHint.IsVisible = hint is not null;
        DropHint.Classes.Set("invalid", !valid);

        if (!ReferenceEquals(_dropHighlight, node))
        {
            if (_dropHighlight is not null)
                _dropHighlight.IsDropTarget = false;
            _dropHighlight = node;
            if (node is not null)
                node.IsDropTarget = true;
        }

        TreeFrame.Classes.Set("droproot", rootTarget);
    }

    private async void OnTreeKeyDown(object? sender, KeyEventArgs e)
    {
        try
        {
            if (ViewModel is not { SelectedNode: { IsDirectory: true } node } vm)
                return;
            if (e.Key == Key.Right && !node.IsExpanded)
            {
                e.Handled = true;
                await vm.ExpandAsync(node);
            }
            else if (e.Key == Key.Left && node.IsExpanded)
            {
                e.Handled = true;
                vm.Collapse(node);
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await vm.ToggleNodeCommand.ExecuteAsync(node);
            }
        }
        catch (Exception ex)
        {
            AppErrors.Report("Belge Tarama", "İşlem sırasında hata oluştu.", ex);
        }
    }

    private async void OnTreeDoubleTapped(object? sender, TappedEventArgs e)
    {
        try
        {
            // Oka çift tıklama zaten iki kez açıp kapatır; satıra çift tıklama açar/kapatır.
            if (e.Source is Control source && source.FindAncestorOfType<Button>(includeSelf: true) is not null)
                return;
            if (ViewModel is { SelectedNode: { IsDirectory: true } node } vm)
                await vm.ToggleNodeCommand.ExecuteAsync(node);
        }
        catch (Exception ex)
        {
            AppErrors.Report("Belge Tarama", "İşlem sırasında hata oluştu.", ex);
        }
    }
}
