using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using MediaRecovery.Models;
using MediaRecovery.Services;

namespace MediaRecovery.ViewModels;

public class LibraryToolsViewModel : ViewModelBase
{
    private readonly VideoLibraryService _libraryService = new();
    private readonly VideoCompressionService _compressionService = new();
    private readonly Action<string>? _onSendToRepair;
    private readonly Action<string>? _onSendToConverter;

    private CancellationTokenSource? _cts;

    // Carpetas
    private string _folderPathA = string.Empty;
    private string _folderPathB = string.Empty;
    private bool _isRecursive = true;
    private bool _compareTwoFolders;

    // Herramienta activa
    // 0 = Analizador Metadatos / Dispositivos
    // 1 = Buscador de Videos (Horizontal / Vertical)
    // 2 = Videos Rotos o Dañados
    // 3 = Videos Sin Compresión / Pesados
    // 4 = Buscador de Duplicados
    private int _selectedToolIndex = 0;

    // Filtros de fecha (Analizador)
    private string _selectedMonth = "Todos";
    private string _selectedYear = "Todos";

    // Filtros Buscador de Orientación
    private string _searchWord = string.Empty;
    private string _selectedOrientationFilter = "Todos";
    public List<string> OrientationFilterList { get; } = ["Todos", "Horizontal", "Vertical"];

    // Compresión a 1080p
    private int _compressionQualityIndex = 0;
    private int _compressionOutputIndex = 0;
    private bool _compressionUseGpu = true;
    private bool _isCompressing;
    private double _compressionProgress;
    private string _compressionLog = string.Empty;
    private CancellationTokenSource? _compressCts;
    public List<string> CompressionQualityList { get; } = ["Alta (CQ 20)", "Equilibrada (CQ 23)", "Máximo ahorro (CQ 26)"];
    public List<string> CompressionOutputList { get; } = ["Misma carpeta (_1080p)", "Subcarpeta \\1080p", "Reemplazar original (a Papelera)"];

    // Opciones Videos Rotos
    private bool _deepDecodeCheck;

    // Opciones Videos Pesados
    private double _minBitrateMbps = 40.0;
    private double _minSizeGB = 1.0;

    // Estado UI
    private bool _isScanning;
    private double _scanProgress;
    private string _statusText = "Seleccione una carpeta para comenzar.";
    private string _metricsText = string.Empty;

    // Resultados
    private ObservableCollection<VideoMetadataItem> _metadataItems = [];
    private ObservableCollection<DeviceSummaryItem> _deviceSummaries = [];
    private DeviceSummaryItem? _selectedDeviceSummary;
    private VideoMetadataItem? _selectedMetadataItem;

    private ObservableCollection<BrokenVideoItem> _brokenItems = [];
    private BrokenVideoItem? _selectedBrokenItem;

    private ObservableCollection<HeavyVideoItem> _heavyItems = [];
    private HeavyVideoItem? _selectedHeavyItem;

    private ObservableCollection<DuplicateVideoItem> _duplicateItems = [];
    private DuplicateVideoItem? _selectedDuplicateItem;

    public List<string> MonthsList { get; } =
    [
        "Todos", "Enero", "Febrero", "Marzo", "Abril", "Mayo", "Junio",
        "Julio", "Agosto", "Septiembre", "Octubre", "Noviembre", "Diciembre"
    ];

    public List<string> YearsList { get; } = ["Todos", "2026", "2025", "2024", "2023", "2022", "2021", "2020", "2019", "2018"];

    public LibraryToolsViewModel(Action<string>? onSendToRepair = null, Action<string>? onSendToConverter = null)
    {
        _onSendToRepair = onSendToRepair;
        _onSendToConverter = onSendToConverter;

        BrowseFolderACommand = new RelayCommand(_ => BrowseFolderA());
        BrowseFolderBCommand = new RelayCommand(_ => BrowseFolderB());

        StartScanCommand = new RelayCommand(async _ => await StartScanAsync(), _ => !IsScanning && Directory.Exists(FolderPathA));
        CancelScanCommand = new RelayCommand(_ => CancelScan(), _ => IsScanning);

        OpenFileLocationCommand = new RelayCommand(param => OpenFileInExplorer(param as string));
        SendToRepairCommand = new RelayCommand(param => SendToRepair(param as string));
        SendToConverterCommand = new RelayCommand(param => SendToConverter(param as string));

        ExportCsvSummaryCommand = new RelayCommand(_ => ExportCsv(false), _ => DeviceSummaries.Count > 0);
        ExportCsvDetailCommand = new RelayCommand(_ => ExportCsv(true), _ => MetadataItems.Count > 0);

        DeleteDuplicateCommand = new RelayCommand(param => DeleteDuplicateFile(param as DuplicateVideoItem));

        LoadLastScan();
        Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            HookWindowClosing();
            await CheckInterruptedCompressionsAsync();
        }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);

        SelectAllVisibleCommand = new RelayCommand(_ => SetSelection(FilteredOrientationVideos, true), _ => !IsCompressing);
        SelectVertical4KCommand = new RelayCommand(_ => SelectByOrientation("Vertical"), _ => !IsCompressing);
        SelectHorizontal4KCommand = new RelayCommand(_ => SelectByOrientation("Horizontal"), _ => !IsCompressing);
        ClearSelectionCommand = new RelayCommand(_ => SetSelection(MetadataItems, false), _ => !IsCompressing);
        CompressSelectedCommand = new RelayCommand(async _ => await CompressSelectedAsync(), _ => !IsCompressing && !IsScanning && MetadataItems.Any(x => x.IsSelected));
        CancelCompressionCommand = new RelayCommand(_ => _compressCts?.Cancel(), _ => IsCompressing);
        OpenHistoryCommand = new RelayCommand(_ => OpenHistory());
        RefreshHistoryTotals();
        DeleteConvertedOriginalsCommand = new RelayCommand(async _ => await DeleteConvertedOriginalsAsync(),
            _ => !IsCompressing && !IsScanning && MetadataItems.Any(x => !string.IsNullOrEmpty(x.CompressedPath)));
    }

    // Propiedades de configuración
    public string FolderPathA { get => _folderPathA; set { SetField(ref _folderPathA, SanitizeFolderPath(value)); CommandManager.InvalidateRequerySuggested(); } }
    public string FolderPathB { get => _folderPathB; set => SetField(ref _folderPathB, SanitizeFolderPath(value)); }
    public bool IsRecursive { get => _isRecursive; set => SetField(ref _isRecursive, value); }
    public bool CompareTwoFolders { get => _compareTwoFolders; set => SetField(ref _compareTwoFolders, value); }

    public int SelectedToolIndex { get => _selectedToolIndex; set => SetField(ref _selectedToolIndex, value); }

    public string SelectedMonth { get => _selectedMonth; set => SetField(ref _selectedMonth, value); }
    public string SelectedYear { get => _selectedYear; set => SetField(ref _selectedYear, value); }

    public string SearchWord
    {
        get => _searchWord;
        set
        {
            if (SetField(ref _searchWord, value))
            {
                OnPropertyChanged(nameof(FilteredOrientationVideos));
            }
        }
    }

    public string SelectedOrientationFilter
    {
        get => _selectedOrientationFilter;
        set
        {
            if (SetField(ref _selectedOrientationFilter, value))
            {
                OnPropertyChanged(nameof(FilteredOrientationVideos));
            }
        }
    }

    public int CompressionQualityIndex { get => _compressionQualityIndex; set { if (SetField(ref _compressionQualityIndex, value)) UpdateSelectionSummary(); } }
    public int CompressionOutputIndex { get => _compressionOutputIndex; set => SetField(ref _compressionOutputIndex, value); }
    public bool CompressionUseGpu { get => _compressionUseGpu; set => SetField(ref _compressionUseGpu, value); }
    public bool IsCompressing { get => _isCompressing; set { SetField(ref _isCompressing, value); CommandManager.InvalidateRequerySuggested(); } }
    public double CompressionProgress { get => _compressionProgress; set => SetField(ref _compressionProgress, value); }
    public string CompressionLog { get => _compressionLog; set => SetField(ref _compressionLog, value); }

    private string _selectionSummary = "Ningún video marcado.";
    public string SelectionSummary { get => _selectionSummary; set => SetField(ref _selectionSummary, value); }

    public bool DeepDecodeCheck { get => _deepDecodeCheck; set => SetField(ref _deepDecodeCheck, value); }
    public double MinBitrateMbps { get => _minBitrateMbps; set => SetField(ref _minBitrateMbps, value); }
    public double MinSizeGB { get => _minSizeGB; set => SetField(ref _minSizeGB, value); }

    // Progreso
    public bool IsScanning { get => _isScanning; set { SetField(ref _isScanning, value); CommandManager.InvalidateRequerySuggested(); } }
    public double ScanProgress { get => _scanProgress; set => SetField(ref _scanProgress, value); }
    public string StatusText { get => _statusText; set => SetField(ref _statusText, value); }
    public string MetricsText { get => _metricsText; set => SetField(ref _metricsText, value); }

    // Colecciones de resultados
    public ObservableCollection<VideoMetadataItem> MetadataItems { get => _metadataItems; set => SetField(ref _metadataItems, value); }
    public ObservableCollection<DeviceSummaryItem> DeviceSummaries { get => _deviceSummaries; set => SetField(ref _deviceSummaries, value); }
    public DeviceSummaryItem? SelectedDeviceSummary
    {
        get => _selectedDeviceSummary;
        set
        {
            if (SetField(ref _selectedDeviceSummary, value))
            {
                OnPropertyChanged(nameof(FilteredVideosForSelectedDevice));
            }
        }
    }
    public VideoMetadataItem? SelectedMetadataItem { get => _selectedMetadataItem; set => SetField(ref _selectedMetadataItem, value); }

    public IEnumerable<VideoMetadataItem> FilteredVideosForSelectedDevice
    {
        get
        {
            if (SelectedDeviceSummary == null) return MetadataItems;
            return MetadataItems.Where(x => x.DeviceModel.Equals(SelectedDeviceSummary.DeviceModel, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IEnumerable<VideoMetadataItem> FilteredOrientationVideos
    {
        get
        {
            IEnumerable<VideoMetadataItem> result = MetadataItems;

            if (!string.IsNullOrWhiteSpace(SearchWord))
            {
                result = result.Where(x => x.FileName.Contains(SearchWord, StringComparison.OrdinalIgnoreCase) ||
                                           x.Directory.Contains(SearchWord, StringComparison.OrdinalIgnoreCase));
            }

            if (SelectedOrientationFilter == "Vertical")
            {
                result = result.Where(x => x.Orientation.Equals("Vertical", StringComparison.OrdinalIgnoreCase));
            }
            else if (SelectedOrientationFilter == "Horizontal")
            {
                result = result.Where(x => x.Orientation.Equals("Horizontal", StringComparison.OrdinalIgnoreCase));
            }

            return result;
        }
    }

    public ObservableCollection<BrokenVideoItem> BrokenItems { get => _brokenItems; set => SetField(ref _brokenItems, value); }
    public BrokenVideoItem? SelectedBrokenItem { get => _selectedBrokenItem; set => SetField(ref _selectedBrokenItem, value); }

    public ObservableCollection<HeavyVideoItem> HeavyItems { get => _heavyItems; set => SetField(ref _heavyItems, value); }
    public HeavyVideoItem? SelectedHeavyItem { get => _selectedHeavyItem; set => SetField(ref _selectedHeavyItem, value); }

    public ObservableCollection<DuplicateVideoItem> DuplicateItems { get => _duplicateItems; set => SetField(ref _duplicateItems, value); }
    public DuplicateVideoItem? SelectedDuplicateItem { get => _selectedDuplicateItem; set => SetField(ref _selectedDuplicateItem, value); }

    // Comandos
    public ICommand BrowseFolderACommand { get; }
    public ICommand BrowseFolderBCommand { get; }
    public ICommand StartScanCommand { get; }
    public ICommand CancelScanCommand { get; }
    public ICommand OpenFileLocationCommand { get; }
    public ICommand SendToRepairCommand { get; }
    public ICommand SendToConverterCommand { get; }
    public ICommand ExportCsvSummaryCommand { get; }
    public ICommand ExportCsvDetailCommand { get; }
    public ICommand DeleteDuplicateCommand { get; }
    public ICommand SelectAllVisibleCommand { get; }
    public ICommand SelectVertical4KCommand { get; }
    public ICommand SelectHorizontal4KCommand { get; }
    public ICommand ClearSelectionCommand { get; }
    public ICommand CompressSelectedCommand { get; }
    public ICommand CancelCompressionCommand { get; }
    public ICommand DeleteConvertedOriginalsCommand { get; }
    public ICommand OpenHistoryCommand { get; }

    private string _historyTotals = string.Empty;
    public string HistoryTotals { get => _historyTotals; set => SetField(ref _historyTotals, value); }

    // ───────────── Historial permanente de ahorro (CSV) ─────────────
    private static string HistoryPath => Path.Combine(Path.GetDirectoryName(LastScanPath)!, "historial_compresion.csv");
    private static readonly object HistoryLock = new();

    private static string Csv(string v) => "\"" + (v ?? string.Empty).Replace("\"", "\"\"") + "\"";

    private void AppendHistory(string action, string original, long originalBytes, string output, long outputBytes, long freedBytes, string detail = "")
    {
        try
        {
            lock (HistoryLock)
            {
                bool isNew = !File.Exists(HistoryPath);
                using var w = new StreamWriter(HistoryPath, append: true, new System.Text.UTF8Encoding(true));
                if (isNew) w.WriteLine("Fecha;Acción;Original;Tamaño original (MB);Resultado;Tamaño resultado (MB);Liberado (MB);Detalle");
                static string Mb(long b) => (b / 1048576.0).ToString("F1", System.Globalization.CultureInfo.GetCultureInfo("es-AR"));
                w.WriteLine(string.Join(";", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), action, Csv(original), Mb(originalBytes),
                    Csv(output), Mb(outputBytes), Mb(freedBytes), Csv(detail)));
            }
        }
        catch { }
        RefreshHistoryTotals();
    }

    private void RefreshHistoryTotals()
    {
        try
        {
            if (!File.Exists(HistoryPath)) { HistoryTotals = "Historial: sin registros todavía"; return; }
            int conv = 0, del = 0; double freedMb = 0;
            var es = System.Globalization.CultureInfo.GetCultureInfo("es-AR");
            foreach (var line in File.ReadLines(HistoryPath).Skip(1))
            {
                var f = new List<string>(); var sb = new System.Text.StringBuilder(); bool q = false;
                foreach (char c in line) { if (c == '"') q = !q; else if (c == ';' && !q) { f.Add(sb.ToString()); sb.Clear(); } else sb.Append(c); }
                f.Add(sb.ToString());
                if (f.Count < 7) continue;
                if (f[1] == "Comprimido") conv++; else if (f[1] == "Original borrado") del++;
                if (double.TryParse(f[6], System.Globalization.NumberStyles.Float, es, out var mb)) freedMb += mb;
            }
            HistoryTotals = $"Historial: {conv} comprimidos • {del} originales borrados • {FormatBytes((long)(freedMb * 1048576))} liberados";
        }
        catch { HistoryTotals = string.Empty; }
    }

    private static void OpenHistory()
    {
        if (!File.Exists(HistoryPath))
        {
            MessageBox.Show("Todavía no hay registros. El historial se crea con la primera compresión.", "Historial", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(HistoryPath) { UseShellExecute = true }); }
        catch { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{HistoryPath}\""); }
    }

    private void BrowseFolderA()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Seleccionar carpeta principal de videos" };
        if (dlg.ShowDialog() == true)
        {
            FolderPathA = dlg.FolderName;
        }
    }

    private void BrowseFolderB()
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Seleccionar segunda carpeta para comparar duplicados" };
        if (dlg.ShowDialog() == true)
        {
            FolderPathB = dlg.FolderName;
        }
    }

    private async Task StartScanAsync()
    {
        if (string.IsNullOrWhiteSpace(FolderPathA) || !Directory.Exists(FolderPathA))
        {
            MessageBox.Show("Seleccione una carpeta válida antes de iniciar el análisis.", "Carpeta no encontrada", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        IsScanning = true;
        ScanProgress = 0;
        StatusText = "Buscando archivos de video...";
        MetricsText = string.Empty;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        try
        {
            var filesA = await Task.Run(() => _libraryService.FindVideoFiles(FolderPathA, IsRecursive), token);
            if (token.IsCancellationRequested) return;

            if (filesA.Count == 0)
            {
                StatusText = "No se encontraron videos compatibles en la carpeta seleccionada.";
                IsScanning = false;
                return;
            }

            StatusText = $"Se encontraron {filesA.Count} videos. Iniciando procesamiento...";

            switch (SelectedToolIndex)
            {
                case 0:
                    // 1. Analizador de Metadatos / Dispositivos
                    await ExecuteMetadataScanAsync(filesA, token);
                    break;

                case 1:
                    // 2. Buscador de Videos Horizontales / Verticales
                    await ExecuteOrientationSearchScanAsync(filesA, token);
                    break;

                case 2:
                    // 3. Videos Rotos o Dañados
                    await ExecuteBrokenVideosScanAsync(filesA, token);
                    break;

                case 3:
                    // 4. Videos Sin Compresión / Pesados
                    await ExecuteHeavyVideosScanAsync(filesA, token);
                    break;

                case 4:
                    // 5. Buscador de Duplicados
                    await ExecuteDuplicateScanAsync(filesA, token);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            StatusText = "Operación cancelada por el usuario.";
        }
        catch (Exception ex)
        {
            StatusText = $"Error durante el análisis: {ex.Message}";
        }
        finally
        {
            IsScanning = false;
        }
    }

    private async Task ExecuteMetadataScanAsync(List<string> files, CancellationToken token)
    {
        MetadataItems.Clear();
        DeviceSummaries.Clear();

        int? monthFilter = SelectedMonth != "Todos" ? MonthsList.IndexOf(SelectedMonth) : null;
        int? yearFilter = int.TryParse(SelectedYear, out int y) ? y : null;

        var items = await _libraryService.ScanMetadataAsync(
            files,
            monthFilter,
            yearFilter,
            onProgress: (done, total, file) =>
            {
                ScanProgress = (done / (double)total) * 100.0;
                StatusText = $"Analizando metadatos ({done}/{total}): {file}";
            },
            cancellationToken: token);

        if (token.IsCancellationRequested) return;

        MetadataItems = new ObservableCollection<VideoMetadataItem>(items);
        OnPropertyChanged(nameof(FilteredVideosForSelectedDevice));

        var summaries = _libraryService.BuildDeviceSummaries(items);
        DeviceSummaries = new ObservableCollection<DeviceSummaryItem>(summaries);

        int totalV = items.Count(x => x.Orientation.Equals("Vertical", StringComparison.OrdinalIgnoreCase));
        int totalH = items.Count(x => x.Orientation.Equals("Horizontal", StringComparison.OrdinalIgnoreCase));

        StatusText = $"Análisis finalizado: {items.Count:N0} videos analizados.";
        DetectExistingConversions();
        SaveLastScan();
        MetricsText = $"{items.Count:N0} videos  •  {totalV:N0} verticales  •  {totalH:N0} horizontales  •  {summaries.Count} dispositivos";
    }

    private async Task ExecuteOrientationSearchScanAsync(List<string> files, CancellationToken token)
    {
        MetadataItems.Clear();

        var items = await _libraryService.ScanMetadataAsync(
            files,
            filterMonth: null,
            filterYear: null,
            onProgress: (done, total, file) =>
            {
                ScanProgress = (done / (double)total) * 100.0;
                StatusText = $"Analizando orientación ({done}/{total}): {file}";
            },
            cancellationToken: token);

        if (token.IsCancellationRequested) return;

        MetadataItems = new ObservableCollection<VideoMetadataItem>(items);
        foreach (var it in items) it.PropertyChanged += OnMetadataItemPropertyChanged;
        UpdateSelectionSummary();
        OnPropertyChanged(nameof(FilteredOrientationVideos));

        int totalV = items.Count(x => x.Orientation.Equals("Vertical", StringComparison.OrdinalIgnoreCase));
        int totalH = items.Count(x => x.Orientation.Equals("Horizontal", StringComparison.OrdinalIgnoreCase));

        StatusText = $"Búsqueda lista: {items.Count:N0} videos analizados.";
        DetectExistingConversions();
        SaveLastScan();
        MetricsText = $"{items.Count:N0} videos en total  •  {totalV:N0} verticales  •  {totalH:N0} horizontales";
    }

    private async Task ExecuteBrokenVideosScanAsync(List<string> files, CancellationToken token)
    {
        BrokenItems.Clear();

        var broken = await _libraryService.ScanBrokenVideosAsync(
            files,
            deepDecodeCheck: DeepDecodeCheck,
            onProgress: (done, total, file) =>
            {
                ScanProgress = (done / (double)total) * 100.0;
                StatusText = $"Comprobando integridad ({done}/{total}): {file}";
            },
            cancellationToken: token);

        if (token.IsCancellationRequested) return;

        BrokenItems = new ObservableCollection<BrokenVideoItem>(broken);

        int proResCount = broken.Count(x => x.IsProResCandidate);
        StatusText = $"Comprobación completada: {broken.Count:N0} videos con fallas detectados.";
        MetricsText = broken.Count == 0
            ? "¡Excelente! No se detectaron videos dañados."
            : $"{broken.Count:N0} dañados  •  {proResCount:N0} con tramas ProRes recuperables";
    }

    private async Task ExecuteHeavyVideosScanAsync(List<string> files, CancellationToken token)
    {
        HeavyItems.Clear();

        var heavy = await _libraryService.ScanHeavyVideosAsync(
            files,
            minBitrateMbps: MinBitrateMbps,
            minSizeGB: MinSizeGB,
            onProgress: (done, total, file) =>
            {
                ScanProgress = (done / (double)total) * 100.0;
                StatusText = $"Inspeccionando codecs ({done}/{total}): {file}";
            },
            cancellationToken: token);

        if (token.IsCancellationRequested) return;

        HeavyItems = new ObservableCollection<HeavyVideoItem>(heavy);

        double totalGb = heavy.Sum(x => x.SizeBytes) / (1024.0 * 1024.0 * 1024.0);
        StatusText = $"Búsqueda finalizada: {heavy.Count:N0} videos pesados o sin compresión encontrados.";
        MetricsText = $"{heavy.Count:N0} archivos  •  Ocupan {totalGb:F2} GB en total";
    }

    private async Task ExecuteDuplicateScanAsync(List<string> filesA, CancellationToken token)
    {
        DuplicateItems.Clear();

        List<string>? filesB = null;
        if (CompareTwoFolders && !string.IsNullOrWhiteSpace(FolderPathB) && Directory.Exists(FolderPathB))
        {
            filesB = await Task.Run(() => _libraryService.FindVideoFiles(FolderPathB, IsRecursive), token);
        }

        var dupes = await _libraryService.ScanDuplicatesAsync(
            filesA,
            filesB,
            onProgress: (done, total, file) =>
            {
                ScanProgress = total > 0 ? (done / (double)total) * 100.0 : 0;
                StatusText = $"Comparando firmas ({done}/{total}): {file}";
            },
            cancellationToken: token);

        if (token.IsCancellationRequested) return;

        DuplicateItems = new ObservableCollection<DuplicateVideoItem>(dupes);

        int groupsCount = dupes.Select(x => x.GroupId).Distinct().Count();
        long wastedBytes = dupes.Where(x => !x.IsPrimary).Sum(x => x.SizeBytes);
        double wastedGb = wastedBytes / (1024.0 * 1024.0 * 1024.0);

        StatusText = $"Búsqueda finalizada: {groupsCount} grupos de videos duplicados encontrados.";
        MetricsText = dupes.Count == 0
            ? "No se encontraron videos duplicados."
            : $"{dupes.Count} archivos en {groupsCount} grupos  •  Espacio recuperable: ~{wastedGb:F2} GB";
    }

    // ───────────── Registro del último escaneo ─────────────

    private sealed class LastScanRecord
    {
        public string Folder { get; set; } = string.Empty;
        public bool Recursive { get; set; }
        public DateTime ScannedAt { get; set; }
        public List<LastScanEntry> Items { get; set; } = [];
    }

    private sealed class LastScanEntry
    {
        public string FilePath { get; set; } = string.Empty;
        public string DeviceModel { get; set; } = string.Empty;
        public string Orientation { get; set; } = string.Empty;
        public string Resolution { get; set; } = string.Empty;
        public int Rotation { get; set; }
        public double Duration { get; set; }
        public long SizeBytes { get; set; }
        public DateTime DateModified { get; set; }
        public string CompressionStatus { get; set; } = string.Empty;
        public string CompressedPath { get; set; } = string.Empty;
    }

    private static string LastScanPath
    {
        get
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MediaRecoveryStudio");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, "last_scan.json");
        }
    }

    private void SaveLastScan()
    {
        try
        {
            var record = new LastScanRecord
            {
                Folder = FolderPathA,
                Recursive = IsRecursive,
                ScannedAt = DateTime.Now,
                Items = MetadataItems.Select(x => new LastScanEntry
                {
                    FilePath = x.FilePath, DeviceModel = x.DeviceModel, Orientation = x.Orientation,
                    Resolution = x.Resolution, Rotation = x.Rotation, Duration = x.Duration,
                    SizeBytes = x.SizeBytes, DateModified = x.DateModified, CompressionStatus = x.CompressionStatus,
                    CompressedPath = x.CompressedPath
                }).ToList()
            };
            File.WriteAllText(LastScanPath, System.Text.Json.JsonSerializer.Serialize(record));
        }
        catch { }
    }

    private void LoadLastScan()
    {
        try
        {
            if (!File.Exists(LastScanPath)) return;
            var record = System.Text.Json.JsonSerializer.Deserialize<LastScanRecord>(File.ReadAllText(LastScanPath));
            if (record == null || record.Items.Count == 0) return;

            var items = record.Items
                .Where(e => File.Exists(e.FilePath))
                .Select(e => new VideoMetadataItem
                {
                    FilePath = e.FilePath, DeviceModel = e.DeviceModel, Orientation = e.Orientation,
                    Resolution = e.Resolution, Rotation = e.Rotation, Duration = e.Duration,
                    SizeBytes = e.SizeBytes, DateModified = e.DateModified, CompressionStatus = e.CompressionStatus,
                    CompressedPath = e.CompressedPath ?? string.Empty
                })
                .ToList();
            if (items.Count == 0) return;

            _folderPathA = record.Folder;
            _isRecursive = record.Recursive;
            MetadataItems = new ObservableCollection<VideoMetadataItem>(items);
            foreach (var it in items) it.PropertyChanged += OnMetadataItemPropertyChanged;
            DeviceSummaries = new ObservableCollection<DeviceSummaryItem>(_libraryService.BuildDeviceSummaries(items));

            int totalV = items.Count(x => x.Orientation.Equals("Vertical", StringComparison.OrdinalIgnoreCase));
            StatusText = $"Último escaneo restaurado ({record.ScannedAt:dd/MM/yyyy HH:mm}). Pulse Buscar para actualizar; los archivos sin cambios se leen de la caché.";
            MetricsText = $"{items.Count:N0} videos  •  {totalV:N0} verticales  •  {items.Count - totalV:N0} horizontales";
            DetectExistingConversions();
            UpdateSelectionSummary();
        }
        catch { }
    }

    // ───────────── Detección de compresiones interrumpidas ─────────────
    // Antes de comprimir cada archivo se anota en un "diario". Si la app se cierra o se cuelga
    // a mitad de camino, la entrada queda ahí y al próximo inicio se limpia el archivo incompleto.

    private sealed record JournalEntry(string Input, string Output, DateTime StartedAt);

    private static readonly object JournalLock = new();

    private static string JournalPath => Path.Combine(Path.GetDirectoryName(LastScanPath)!, "compression_journal.json");

    private static List<JournalEntry> ReadJournal()
    {
        try
        {
            if (File.Exists(JournalPath))
                return System.Text.Json.JsonSerializer.Deserialize<List<JournalEntry>>(File.ReadAllText(JournalPath)) ?? [];
        }
        catch { }
        return [];
    }

    private static void WriteJournal(List<JournalEntry> entries)
    {
        try
        {
            if (entries.Count == 0) { if (File.Exists(JournalPath)) File.Delete(JournalPath); return; }
            File.WriteAllText(JournalPath, System.Text.Json.JsonSerializer.Serialize(entries));
        }
        catch { }
    }

    private static void AddJournalEntry(string input, string output)
    {
        lock (JournalLock)
        {
            var list = ReadJournal();
            list.RemoveAll(e => e.Input.Equals(input, StringComparison.OrdinalIgnoreCase));
            list.Add(new JournalEntry(input, output, DateTime.Now));
            WriteJournal(list);
        }
    }

    private static void RemoveJournalEntry(string input)
    {
        lock (JournalLock)
        {
            var list = ReadJournal();
            if (list.RemoveAll(e => e.Input.Equals(input, StringComparison.OrdinalIgnoreCase)) > 0) WriteJournal(list);
        }
    }

    private void HookWindowClosing()
    {
        var win = Application.Current?.MainWindow;
        if (win == null) return;
        win.Closing += (_, e) =>
        {
            if (!IsCompressing) return;
            var r = MessageBox.Show(
                "Hay una compresión en curso.\n\nSi cierra ahora, el archivo que se está convirtiendo quedará incompleto y se descartará; " +
                "el original no se modifica. La próxima vez que abra la app se detectará y podrá volver a comprimirlo.\n\n¿Cerrar igual?",
                "Compresión en curso", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
            if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
            _compressCts?.Cancel(); // detiene ffmpeg; el diario queda para limpiar en el próximo inicio
        };
    }

    private async Task CheckInterruptedCompressionsAsync()
    {
        List<JournalEntry> entries;
        lock (JournalLock) entries = ReadJournal();
        if (entries.Count == 0) return;

        var report = new List<string>();
        foreach (var entry in entries)
        {
            string name = Path.GetFileName(entry.Input);
            try
            {
                bool inputExists = File.Exists(entry.Input);

                if (File.Exists(entry.Output))
                {
                    // ¿El archivo de salida está completo? (legible y con la duración del original)
                    var outInfo = await VideoCompressionService.ProbeAsync(entry.Output);
                    var inInfo = inputExists ? await VideoCompressionService.ProbeAsync(entry.Input) : null;
                    bool complete = outInfo != null && outInfo.Duration > 0 &&
                                    (inInfo == null || Math.Abs(outInfo.Duration - inInfo.Duration) <= Math.Max(0.5, inInfo.Duration * 0.01));

                    if (!inputExists && complete)
                    {
                        // Modo "reemplazar": el original ya se había borrado y faltaba renombrar el nuevo
                        File.Move(entry.Output, entry.Input);
                        report.Add($"• {name}: se completó el reemplazo pendiente.");
                        AppendCompressionLog($"[Recuperado] {name}: se terminó de reemplazar el original con la versión 1080p.");
                        continue;
                    }

                    if (complete)
                    {
                        report.Add($"• {name}: la versión 1080p estaba completa, se conserva.");
                        var done = MetadataItems.FirstOrDefault(x => x.FilePath.Equals(entry.Input, StringComparison.OrdinalIgnoreCase));
                        if (done != null && !entry.Output.Contains(".__1080p_tmp")) { done.CompressedPath = entry.Output; done.CompressionStatus = "OK (recuperado)"; }
                        continue;
                    }

                    File.Delete(entry.Output);
                    AppendCompressionLog($"[Interrumpido] {name}: se eliminó el archivo incompleto {Path.GetFileName(entry.Output)}.");
                }

                if (!inputExists)
                {
                    report.Add($"• {name}: no se encuentra el original ni una versión completa. Revise la carpeta.");
                    continue;
                }

                report.Add($"• {name}: conversión incompleta descartada. Quedó marcado para volver a comprimir.");
                var item = MetadataItems.FirstOrDefault(x => x.FilePath.Equals(entry.Input, StringComparison.OrdinalIgnoreCase));
                if (item != null)
                {
                    item.CompressedPath = string.Empty;
                    item.CompressionStatus = "Interrumpido";
                    item.IsSelected = item.IsAbove1080p;
                }
            }
            catch (Exception ex)
            {
                report.Add($"• {name}: no se pudo revisar ({ex.Message}).");
            }
        }

        lock (JournalLock) WriteJournal([]);
        SaveLastScan();
        UpdateSelectionSummary();
        CommandManager.InvalidateRequerySuggested();

        MessageBox.Show(
            "La última compresión se interrumpió (la app se cerró antes de terminar).\n\n" + string.Join("\n", report) +
            "\n\nLos originales no se modificaron. Puede volver a comprimir los marcados desde la pestaña Horizontal / Vertical.",
            "Compresión interrumpida detectada", MessageBoxButton.OK, MessageBoxImage.Information);
    }


    // ───────────── Borrar originales 4K ya convertidos ─────────────

    /// <summary>Detecta versiones 1080p ya existentes (p. ej. convertidas con una versión anterior de la app).</summary>
    private void DetectExistingConversions()
    {
        foreach (var it in MetadataItems.Where(x => string.IsNullOrEmpty(x.CompressedPath) && x.IsAbove1080p))
        {
            foreach (var mode in new[] { CompressionOutputMode.MismaCarpetaConSufijo, CompressionOutputMode.Subcarpeta1080p })
            {
                string candidate = VideoCompressionService.BuildOutputPath(it.FilePath, mode);
                if (File.Exists(candidate)) { it.CompressedPath = candidate; break; }
            }
        }
        CommandManager.InvalidateRequerySuggested();
    }

    private static void TryDeleteEmptyFolder(string? dir)
    {
        try
        {
            if (dir != null && Path.GetFileName(dir).Equals("1080p", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch { }
    }

    private static long SafeLength(string path) { try { return new FileInfo(path).Length; } catch { return 0; } }

    private static bool IsNetworkDrive(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).DriveType == DriveType.Network; }
        catch { return false; }
    }

    private async Task DeleteConvertedOriginalsAsync()
    {
        var candidates = MetadataItems.Where(x => !string.IsNullOrEmpty(x.CompressedPath)).ToList();
        if (candidates.Count == 0) return;

        IsCompressing = true;
        var verified = new List<VideoMetadataItem>();
        var rejected = new List<(VideoMetadataItem Item, string Reason)>();

        try
        {
            for (int i = 0; i < candidates.Count; i++)
            {
                var item = candidates[i];
                StatusText = $"Verificando conversiones ({i + 1}/{candidates.Count}): {item.FileName}";
                CompressionProgress = (i + 1) * 100.0 / candidates.Count;

                if (!File.Exists(item.FilePath)) { rejected.Add((item, "el original ya no existe")); continue; }
                if (!File.Exists(item.CompressedPath)) { rejected.Add((item, "no se encuentra el archivo 1080p")); continue; }

                var orig = await VideoCompressionService.ProbeAsync(item.FilePath);
                var conv = await VideoCompressionService.ProbeAsync(item.CompressedPath);
                if (conv == null) { rejected.Add((item, "el 1080p no se puede leer")); continue; }
                if (conv.ShortSide > VideoCompressionService.TargetShortSide) { rejected.Add((item, $"el convertido no es 1080p ({conv.Width}×{conv.Height})")); continue; }
                if (orig != null && orig.Duration > 0 && Math.Abs(conv.Duration - orig.Duration) > Math.Max(0.5, orig.Duration * 0.01))
                {
                    rejected.Add((item, $"duración distinta ({orig.Duration:F1}s vs {conv.Duration:F1}s)"));
                    continue;
                }
                verified.Add(item);
            }
        }
        finally
        {
            IsCompressing = false;
        }

        foreach (var r in rejected)
        {
            r.Item.CompressionStatus = "No verificado";
            AppendCompressionLog($"[Conservado] {r.Item.FileName}: {r.Reason}");
        }

        if (verified.Count == 0)
        {
            StatusText = "Ningún original pasó la verificación; no se borró nada.";
            MessageBox.Show("Ningún archivo pasó la verificación, no se borró nada.\nRevise el registro de compresión para ver el motivo.",
                "Borrar originales 4K", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        long bytes = verified.Sum(x => { try { return new FileInfo(x.FilePath).Length; } catch { return 0L; } });
        var rows = verified.Select(x => new Views.DeleteOriginalRow(
            x.FileName,
            FormatBytes(SafeLength(x.FilePath)),
            Path.GetFileName(x.CompressedPath),
            FormatBytes(SafeLength(x.CompressedPath)))).ToList();
        bool onNetwork = verified.Any(x => x.FilePath.StartsWith(@"\\") || IsNetworkDrive(x.FilePath));

        var dlg = new Views.ConfirmDeleteOriginalsWindow(rows, FormatBytes(bytes),
            rejected.Select(r => $"{r.Item.FileName}: {r.Reason}").ToList(), onNetwork)
        { Owner = Application.Current.MainWindow };
        if (dlg.ShowDialog() != true) { StatusText = "Borrado cancelado."; return; }

        int deleted = 0, renamed = 0;
        long freed = 0;
        foreach (var item in verified)
        {
            try
            {
                long size = new FileInfo(item.FilePath).Length;
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    item.FilePath,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
                deleted++;
                freed += size;
                AppendCompressionLog($"[Borrado] {item.FileName} (queda {Path.GetFileName(item.CompressedPath)})");
                AppendHistory("Original borrado", item.FilePath, size, item.CompressedPath, SafeLength(item.CompressedPath), size,
                    IsNetworkDrive(item.FilePath) ? "Borrado definitivo (carpeta de red)" : "Enviado a la Papelera");

                // Opcional: el 1080p toma el nombre y la ubicación del original (sin "_1080p")
                string remaining = item.CompressedPath;
                if (dlg.RenameConverted && !File.Exists(item.FilePath))
                {
                    try
                    {
                        File.Move(item.CompressedPath, item.FilePath);
                        remaining = item.FilePath;
                        renamed++;
                        AppendCompressionLog($"[Renombrado] {Path.GetFileName(item.CompressedPath)} → {item.FileName}");
                        TryDeleteEmptyFolder(Path.GetDirectoryName(item.CompressedPath));
                    }
                    catch (Exception ex)
                    {
                        AppendCompressionLog($"[Error] No se pudo renombrar {Path.GetFileName(item.CompressedPath)}: {ex.Message}");
                    }
                }

                // Reemplazar la fila del original por la del archivo 1080p que queda
                int index = MetadataItems.IndexOf(item);
                item.PropertyChanged -= OnMetadataItemPropertyChanged;
                MetadataItems.Remove(item);
                var conv = await VideoCompressionService.ProbeAsync(remaining);
                var newItem = new VideoMetadataItem
                {
                    FilePath = remaining,
                    DeviceModel = item.DeviceModel,
                    Orientation = item.Orientation,
                    Resolution = conv != null ? $"{conv.Width}×{conv.Height}" : "1080p",
                    Rotation = 0,
                    Duration = conv?.Duration ?? item.Duration,
                    SizeBytes = SafeLength(remaining),
                    DateModified = item.DateModified,
                    CompressionStatus = "1080p (original borrado)"
                };
                newItem.PropertyChanged += OnMetadataItemPropertyChanged;
                MetadataItems.Insert(Math.Clamp(index, 0, MetadataItems.Count), newItem);
            }
            catch (Exception ex)
            {
                AppendCompressionLog($"[Error] No se pudo borrar {item.FileName}: {ex.Message}");
            }
        }

        OnPropertyChanged(nameof(FilteredOrientationVideos));
        UpdateSelectionSummary();
        SaveLastScan();
        CommandManager.InvalidateRequerySuggested();
        StatusText = $"{deleted} originales 4K borrados" + (renamed > 0 ? $", {renamed} archivos 1080p renombrados con el nombre original." : ".");
        MetricsText = $"{deleted} borrados  •  {FormatBytes(freed)} liberados  •  {renamed} renombrados  •  {rejected.Count} conservados";
    }

    // ───────────── Compresión a 1080p ─────────────

    private void OnMetadataItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoMetadataItem.IsSelected))
        {
            UpdateSelectionSummary();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    private static void SetSelection(IEnumerable<VideoMetadataItem> items, bool selected)
    {
        // Solo tiene sentido marcar videos por encima de 1080p
        foreach (var it in items.ToList())
            it.IsSelected = selected && it.IsAbove1080p;
    }

    private void SelectByOrientation(string orientation)
    {
        foreach (var it in MetadataItems)
            it.IsSelected = it.IsAbove1080p && it.Orientation.Equals(orientation, StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateSelectionSummary()
    {
        var sel = MetadataItems.Where(x => x.IsSelected).ToList();
        if (sel.Count == 0) { SelectionSummary = "Ningún video marcado."; return; }

        long total = sel.Sum(x => x.SizeBytes);
        double factor = CompressionQualityIndex switch { 0 => 0.35, 1 => 0.27, _ => 0.18 };
        long est = (long)(total * factor);
        SelectionSummary = $"{sel.Count} marcados  •  {FormatBytes(total)} → ~{FormatBytes(est)}  (ahorro estimado ~{FormatBytes(total - est)})";
    }

    private static string FormatBytes(long b) => b >= 1L << 30 ? $"{b / (double)(1L << 30):F2} GB" : $"{b / (double)(1L << 20):F0} MB";

    private void AppendCompressionLog(string msg)
    {
        Application.Current?.Dispatcher.Invoke(() => AppendLogEntry(ref _compressionLog, msg, nameof(CompressionLog)));
    }

    private async Task CompressSelectedAsync()
    {
        var selected = MetadataItems.Where(x => x.IsSelected).ToList();
        if (selected.Count == 0) return;

        var quality = (CompressionQuality)CompressionQualityIndex;
        var mode = (CompressionOutputMode)CompressionOutputIndex;

        var confirm = MessageBox.Show(
            $"Se comprimirán {selected.Count} videos a 1080p.\n\nCalidad: {CompressionQualityList[CompressionQualityIndex]}\nDestino: {CompressionOutputList[CompressionOutputIndex]}\n\n" +
            "Se conserva el contenedor y la familia de códec (ProRes → ProRes, HEVC → HEVC), la profundidad de bits, el HDR (HLG/PQ), el audio original y los metadatos." +
            (mode == CompressionOutputMode.ReemplazarOriginal ? "\n\nLos originales se enviarán a la Papelera solo si el archivo nuevo pasa la verificación." : string.Empty) +
            "\n\n¿Continuar?",
            "Comprimir a 1080p", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        IsCompressing = true;
        CompressionProgress = 0;
        _compressCts = new CancellationTokenSource();
        var token = _compressCts.Token;

        foreach (var it in selected) it.CompressionStatus = "En cola";

        int ok = 0, failed = 0, skipped = 0;
        long savedBytes = 0;

        try
        {
            for (int i = 0; i < selected.Count; i++)
            {
                if (token.IsCancellationRequested) break;
                var item = selected[i];
                int index = i;
                item.CompressionStatus = "Comprimiendo 0%";
                StatusText = $"Comprimiendo ({i + 1}/{selected.Count}): {item.FileName}";
                long originalBytes = item.SizeBytes;

                string journalOutput = VideoCompressionService.BuildOutputPath(item.FilePath, mode);
                if (!File.Exists(journalOutput)) AddJournalEntry(item.FilePath, journalOutput);

                var result = await _compressionService.CompressAsync(
                    item.FilePath, quality, mode, CompressionUseGpu,
                    onLog: AppendCompressionLog,
                    onProgress: pct => Application.Current?.Dispatcher.BeginInvoke(() =>
                    {
                        item.CompressionStatus = $"Comprimiendo {pct:F0}%";
                        CompressionProgress = (index + pct / 100.0) / selected.Count * 100.0;
                    }),
                    ct: token);

                RemoveJournalEntry(item.FilePath);

                if (result.Success)
                {
                    ok++;
                    long diff = originalBytes - result.OutputBytes;
                    savedBytes += diff;
                    item.CompressionStatus = $"OK  {FormatBytes(result.OutputBytes)} (−{(originalBytes > 0 ? diff * 100.0 / originalBytes : 0):F0}%)";
                    item.IsSelected = false;
                    if (mode != CompressionOutputMode.ReemplazarOriginal) item.CompressedPath = result.OutputPath ?? string.Empty;
                    if (mode == CompressionOutputMode.ReemplazarOriginal)
                    {
                        var info = await VideoCompressionService.ProbeAsync(item.FilePath, token);
                        item.RefreshFileInfo(info != null ? $"{info.Width}×{info.Height}" : null);
                    }
                    AppendCompressionLog($"[OK] {item.FileName}: {FormatBytes(originalBytes)} → {FormatBytes(result.OutputBytes)}  ({result.OutputPath})");
                    AppendHistory("Comprimido", item.FilePath, originalBytes, result.OutputPath ?? item.FilePath, result.OutputBytes,
                        mode == CompressionOutputMode.ReemplazarOriginal ? Math.Max(0, diff) : 0,
                        mode == CompressionOutputMode.ReemplazarOriginal ? "Original reemplazado" : $"Ahorro de {FormatBytes(Math.Max(0, diff))} al borrar el original");
                }
                else if (result.Message.StartsWith("Omitido"))
                {
                    skipped++;
                    item.CompressionStatus = result.Message;
                    AppendCompressionLog($"[Omitido] {item.FileName}: {result.Message}");
                }
                else if (result.Message.StartsWith(VideoCompressionService.DiskFullPrefix))
                {
                    failed++;
                    item.CompressionStatus = "Disco lleno";
                    AppendCompressionLog($"[Detenido] {item.FileName}: {result.Message}");
                    MessageBox.Show($"{result.Message}\n\nSe detuvo el lote. Libere espacio o elija otro destino y vuelva a intentarlo.",
                        "Sin espacio en disco", MessageBoxButton.OK, MessageBoxImage.Warning);
                    break;
                }
                else
                {
                    failed++;
                    item.CompressionStatus = token.IsCancellationRequested ? "Cancelado" : "Error";
                    AppendCompressionLog($"[Error] {item.FileName}: {result.Message}");
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            AppendCompressionLog($"[Error] {ex.Message}");
        }
        finally
        {
            foreach (var it in selected.Where(x => x.CompressionStatus == "En cola" || x.CompressionStatus.StartsWith("Comprimiendo")))
                it.CompressionStatus = token.IsCancellationRequested ? "Cancelado" : "Pendiente";
            IsCompressing = false;
            if (!token.IsCancellationRequested) CompressionProgress = 100;
            StatusText = token.IsCancellationRequested ? "Compresión cancelada." : "Compresión finalizada.";
            MetricsText = $"{ok} comprimidos  •  {failed} con error  •  {skipped} omitidos  •  Espacio ahorrado: {FormatBytes(Math.Max(0, savedBytes))}";
            UpdateSelectionSummary();
            SaveLastScan();
        }
    }


    private void CancelScan()
    {
        _cts?.Cancel();
        StatusText = "Deteniendo escaneo...";
    }

    private void OpenFileInExplorer(string? filePath)
    {
        try { OpenPathInExplorer(filePath); }
        catch (Exception ex) { MessageBox.Show($"No se pudo abrir la ubicación: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void SendToRepair(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        _onSendToRepair?.Invoke(filePath);
    }

    private void SendToConverter(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        _onSendToConverter?.Invoke(filePath);
    }

    private void DeleteDuplicateFile(DuplicateVideoItem? item)
    {
        if (item == null || string.IsNullOrWhiteSpace(item.FilePath)) return;

        var result = MessageBox.Show(
            $"¿Desea enviar a la Papelera de Reciclaje el archivo duplicado?\n\n{item.FileName}\nUbicación: {item.Directory}",
            "Confirmar eliminación",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            try
            {
                // Enviar a la papelera con la API segura de Windows
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    item.FilePath,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);

                DuplicateItems.Remove(item);
                StatusText = $"Archivo '{item.FileName}' enviado a la Papelera.";
            }
            catch (Exception ex)
            {
                MessageBox.Show($"No se pudo eliminar el archivo: {ex.Message}", "Error al eliminar", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }

    private void ExportCsv(bool exportDetails)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = exportDetails ? "Exportar Detalle de Videos a CSV" : "Exportar Resumen por Dispositivo a CSV",
            Filter = "Archivo CSV (*.csv)|*.csv",
            FileName = exportDetails ? $"detalle_videos_{DateTime.Now:yyyyMMdd_HHmm}.csv" : $"resumen_dispositivos_{DateTime.Now:yyyyMMdd_HHmm}.csv"
        };

        if (dlg.ShowDialog() == true)
        {
            try
            {
                VideoLibraryService.ExportMetadataToCsv(dlg.FileName, MetadataItems, DeviceSummaries, exportDetails);
                MessageBox.Show($"Reporte guardado con éxito en:\n{dlg.FileName}", "Exportación exitosa", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Error al exportar CSV: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
