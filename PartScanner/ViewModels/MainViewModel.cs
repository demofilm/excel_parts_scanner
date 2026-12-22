using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PartScanner.Models;
using PartScanner.Services;

namespace PartScanner.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    readonly AppSettings _settings = AppSettings.Load();
    readonly CameraService _camera = new();
    ExcelService? _excel;
    CancellationTokenSource? _cts;
    int _decoding;

    public MainViewModel()
    {
        ExcelPath = _settings.ExcelPath;
        DatasheetRoot = _settings.DatasheetRoot;
        Engine = (int)_settings.Engine;
        OllamaModel = _settings.OllamaModel;
        ApiKey = _settings.ApiKey;
        _camera.FrameArrived += OnFrame;
        LoadExcel();
        RefreshCameras();
    }

    // ---------------- state ----------------

    [ObservableProperty] public partial string Status { get; set; } = "Maak of kies een foto van het onderdeel.";
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial Bitmap? Photo { get; set; }
    byte[]? _photoBytes;

    public ObservableCollection<string> Cameras { get; } = new();
    [ObservableProperty] public partial string? SelectedCamera { get; set; }
    [ObservableProperty] public partial bool IsCameraOn { get; set; }
    [ObservableProperty] public partial string ExtraText { get; set; } = "";

    // form (one row of the Inventaris sheet)
    public ObservableCollection<string> Categories { get; } = new();
    public ObservableCollection<string> Packages { get; } = new();
    public ObservableCollection<string> Kasten { get; } = new();
    [ObservableProperty] public partial string Kast { get; set; } = "";
    [ObservableProperty] public partial string Lade { get; set; } = "";
    [ObservableProperty] public partial string Vak { get; set; } = "1";
    [ObservableProperty] public partial string Categorie { get; set; } = "";
    [ObservableProperty] public partial string PartType { get; set; } = "";
    [ObservableProperty] public partial string Behuizing { get; set; } = "";
    [ObservableProperty] public partial string Aantal { get; set; } = "1";
    [ObservableProperty] public partial string Opmerking { get; set; } = "";
    [ObservableProperty] public partial string Prijs { get; set; } = "";
    [ObservableProperty] public partial string Markings { get; set; } = "";
    [ObservableProperty] public partial string ExistingInfo { get; set; } = "";
    [ObservableProperty] public partial bool AddToExisting { get; set; }
    InventoryRow? _existing;
    PartInfo _info = new();
    string _aiCategory = "";

    // datasheet + pinout
    public ObservableCollection<DatasheetCandidate> Candidates { get; } = new();
    [ObservableProperty] public partial DatasheetCandidate? SelectedCandidate { get; set; }
    [ObservableProperty] public partial string PdfInfo { get; set; } = "Nog geen datasheet.";
    [ObservableProperty] public partial Bitmap? PinoutImage { get; set; }
    [ObservableProperty] public partial string PinoutText { get; set; } = "";
    [ObservableProperty] public partial int PinoutPage { get; set; } = -1;
    [ObservableProperty] public partial string PageLabel { get; set; } = "";
    byte[]? _pdf;
    string? _pdfSource;
    int _pdfPages;

    // settings
    [ObservableProperty] public partial string ExcelPath { get; set; } = "";
    [ObservableProperty] public partial string DatasheetRoot { get; set; } = "";
    /// <summary>0 = Ollama, 1 = Claude Code, 2 = Claude API (ComboBox index).</summary>
    [ObservableProperty] public partial int Engine { get; set; }
    [ObservableProperty] public partial string OllamaModel { get; set; } = "";
    [ObservableProperty] public partial string ApiKey { get; set; } = "";

    partial void OnPartTypeChanged(string value) => UpdateExisting();

    // ---------------- helpers ----------------

    IRecognizer Ai() => (EngineKind)Engine switch
    {
        EngineKind.ClaudeCode => new ClaudeCodeRecognizer(() => Categories.ToList(), () => Packages.ToList()),
        EngineKind.ClaudeApi => new ClaudeApiRecognizer(_settings, () => Categories.ToList(), () => Packages.ToList()),
        _ => new OllamaRecognizer(_settings, () => Categories.ToList(), () => Packages.ToList()),
    };

    async Task RunAsync(string what, Func<CancellationToken, Task> work)
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        IsBusy = true;
        Status = what + "…";
        try { await work(_cts.Token); }
        catch (OperationCanceledException) { Status = "Afgebroken."; }
        catch (Exception ex) { Status = "Fout: " + ex.Message; }
        finally { IsBusy = false; }
    }

    [RelayCommand] void Cancel() => _cts?.Cancel();

    void LoadExcel()
    {
        try
        {
            _excel = new ExcelService(_settings.ExcelPath);
            _excel.Load();
            Reset(Categories, _excel.Categories);
            Reset(Packages, _excel.Packages);
            Reset(Kasten, _excel.Kasten.Where(k => !k.Contains(':')));
            // few-shot: up to 3 examples per category from the user's own rows
            var examples = _excel.Rows.Where(r => r.Type.Length > 0 && r.Categorie.Length > 0)
                .GroupBy(r => r.Categorie).SelectMany(g => g.Take(3))
                .Select(r => $"{r.Type} -> {r.Categorie}" + (r.Behuizing.Length > 0 ? ", " + r.Behuizing : "")).Take(40).ToList();
            Prompts.Examples = () => examples;
            Status = $"Excel geladen: {_excel.Rows.Count} onderdelen. Maak of kies een foto.";
        }
        catch (Exception ex) { _excel = null; Status = "Excel niet geladen: " + ex.Message; }
    }

    static void Reset<T>(ObservableCollection<T> c, IEnumerable<T> items) { c.Clear(); foreach (var i in items) c.Add(i); }

    void UpdateExisting()
    {
        _existing = string.IsNullOrWhiteSpace(PartType) ? null : _excel?.FindType(PartType);
        ExistingInfo = _existing is { } r
            ? $"Staat al in de inventaris: rij {r.Row}, locatie {r.Kast}-{r.Lade}-{r.Vak}, aantal {r.Aantal}."
            : "";
        AddToExisting = _existing != null;
    }

    static Bitmap ToBitmap(byte[] bytes, int? width = null)
    {
        using var ms = new MemoryStream(bytes);
        return width is int w ? Bitmap.DecodeToWidth(ms, w) : new Bitmap(ms);
    }

    // ---------------- photo input ----------------

    public void LoadPhoto(byte[] bytes)
    {
        try
        {
            _photoBytes = ImagePrep.ToJpeg(bytes, maxSide: 2400, quality: 92);
            Photo = ToBitmap(_photoBytes);
            Status = "Foto geladen. Klik op Herkennen (of F5).";
        }
        catch (Exception ex) { Status = "Foto niet leesbaar: " + ex.Message; }
    }

    [RelayCommand]
    void RefreshCameras()
    {
        try
        {
            Reset(Cameras, CameraService.DeviceNames());
            SelectedCamera = Cameras.FirstOrDefault(c => c == _settings.CameraName) ?? Cameras.FirstOrDefault();
        }
        catch (Exception ex) { Status = "Camera's niet opgevraagd: " + ex.Message; }
    }

    [RelayCommand]
    async Task ToggleCamera()
    {
        if (IsCameraOn) { await _camera.StopAsync(); IsCameraOn = false; Status = "Camera uit."; return; }
        if (SelectedCamera == null) { RefreshCameras(); }
        if (SelectedCamera == null) { Status = "Geen camera gevonden. Sluit de capture-stick/webcam aan en klik ↻."; return; }
        try
        {
            await _camera.StartAsync(SelectedCamera);
            IsCameraOn = true;
            _settings.CameraName = SelectedCamera; _settings.Save();
            Status = $"Camera aan ({_camera.ActiveMode}). Spatie = foto maken + herkennen.";
        }
        catch (Exception ex) { Status = "Camera start niet: " + ex.Message; }
    }

    void OnFrame(byte[] frame)
    {
        if (Interlocked.Exchange(ref _decoding, 1) == 1) return; // drop frames while the UI is busy
        try
        {
            var bmp = ToBitmap(frame, 1280);
            Dispatcher.UIThread.Post(() => { if (IsCameraOn) Photo = bmp; Interlocked.Exchange(ref _decoding, 0); });
        }
        catch { Interlocked.Exchange(ref _decoding, 0); }
    }

    [RelayCommand]
    async Task Capture()
    {
        if (!IsCameraOn) { await ToggleCamera(); return; }
        var snap = _camera.Snapshot();
        if (snap == null) return;
        await _camera.StopAsync();
        IsCameraOn = false;
        LoadPhoto(snap);
        await Recognize();
    }

    // ---------------- recognize ----------------

    [RelayCommand]
    Task Recognize() => RunAsync("Onderdeel herkennen", async ct =>
    {
        if (_photoBytes == null) { Status = "Eerst een foto maken, openen, plakken of erin slepen."; return; }
        var ai = Ai();
        Status = $"Herkennen met {ai.Name}…";
        var sw = Stopwatch.StartNew();
        var jpeg = ImagePrep.ToJpeg(_photoBytes, 1600);
        _info = await Task.Run(() => ai.RecognizeAsync(jpeg, ExtraText, ct), ct);

        PartType = _info.Type;
        _aiCategory = Match(Categories, _info.Category);
        Categorie = _settings.CategoryMap.TryGetValue(_aiCategory, out var learned) ? learned : _aiCategory;
        Behuizing = Match(Packages, _info.Package);
        Opmerking = string.Join(", ", new[] { _info.Manufacturer, _info.Description }.Where(s => !string.IsNullOrWhiteSpace(s)));
        Markings = string.Join("  |  ", _info.MarkingLines);
        Status = $"Herkend in {sw.Elapsed.TotalSeconds:0.0} s ({_info.Confidence}): {_info.Type}. Datasheet zoeken…";

        if (string.IsNullOrWhiteSpace(PartType)) { Status = "Niet herkend. Probeer een scherpere foto, of vul het type zelf in."; return; }
        if (!_info.HasPartNumber)
        {
            ClearPdf();
            Status = $"Herkend in {sw.Elapsed.TotalSeconds:0.0} s als '{PartType}' (geen typenummer, dus geen datasheet gezocht). Controleer, kies een locatie en sla op. 'Zoek datasheet' kan nog steeds.";
            return;
        }
        await FindDatasheetCore(ct);
    });

    static string Match(IEnumerable<string> list, string value) =>
        list.FirstOrDefault(i => string.Equals(i, value, StringComparison.OrdinalIgnoreCase)) ?? value;

    // ---------------- datasheet ----------------

    [RelayCommand] Task FindDatasheet() => RunAsync("Datasheet zoeken", FindDatasheetCore);

    async Task FindDatasheetCore(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(PartType)) { Status = "Vul eerst het type in."; return; }
        ClearPdf();

        // Already on disk? Use that.
        var folder = DatasheetService.PartFolder(_settings, PartType);
        var existing = Directory.Exists(folder) ? Directory.GetFiles(folder, "*.pdf").FirstOrDefault() : null;
        if (existing != null)
        {
            var pinFile = Path.Combine(folder, "pinout.txt");
            await LoadPdfCore(await File.ReadAllBytesAsync(existing, ct), existing, ct, findPinout: !File.Exists(pinFile));
            if (File.Exists(pinFile)) PinoutText = await File.ReadAllTextAsync(pinFile, ct);
            Status = $"Datasheet stond al in de map {folder}.";
            return;
        }

        var found = await DatasheetService.SearchAsync(PartType, ct);
        Reset(Candidates, found);
        if (found.Count == 0) { Status = "Geen datasheets gevonden. Sleep zelf een PDF in het programma."; return; }

        // Try the PDF hits in order until one downloads.
        foreach (var c in found.Where(c => c.Url.Contains(".pdf", StringComparison.OrdinalIgnoreCase)).Take(4).Concat(found.Take(2)).Distinct())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                Status = "Downloaden: " + c.Url;
                var pdf = await DatasheetService.DownloadPdfAsync(c.Url, ct);
                SelectedCandidate = c;
                await LoadPdfCore(pdf, c.Url, ct, findPinout: true);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { }
        }
        Status = $"{found.Count} links gevonden, maar geen directe PDF. Kies er een of sleep zelf een PDF erin.";
    }

    [RelayCommand]
    Task DownloadSelected() => RunAsync("Datasheet downloaden", async ct =>
    {
        if (SelectedCandidate is not { } c) { Status = "Kies eerst een link uit de lijst."; return; }
        var pdf = await DatasheetService.DownloadPdfAsync(c.Url, ct);
        await LoadPdfCore(pdf, c.Url, ct, findPinout: true);
    });

    [RelayCommand]
    void OpenSelectedInBrowser()
    {
        if (SelectedCandidate is { } c) Process.Start(new ProcessStartInfo(c.Url) { UseShellExecute = true });
    }

    public Task LoadPdfFile(string path) => RunAsync("PDF laden", async ct =>
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        if (!DatasheetService.IsPdf(bytes)) { Status = "Dat is geen PDF."; return; }
        await LoadPdfCore(bytes, path, ct, findPinout: true);
    });

    void ClearPdf()
    {
        _pdf = null; _pdfSource = null; _pdfPages = 0;
        PinoutImage = null; PinoutText = ""; PinoutPage = -1; PageLabel = "";
        PdfInfo = "Nog geen datasheet.";
        Candidates.Clear();
    }

    async Task LoadPdfCore(byte[] pdf, string source, CancellationToken ct, bool findPinout)
    {
        _pdf = pdf; _pdfSource = source;
        _pdfPages = DatasheetService.PageCount(pdf);
        PdfInfo = $"{_pdfPages} pagina's, {pdf.Length / 1024} KB — {source}";
        ShowPage(0);
        if (!findPinout) return;

        var log = new Progress<string>(s => Status = s);
        var part = PartType;
        var ai = Ai();
        var r = await Task.Run(() => PinoutService.FindAsync(pdf, part, ai, log, ct), ct);
        if (r == null) { Status = "Datasheet geladen; pinout niet automatisch gevonden. Blader naar de pinout-pagina en klik 'Lees pinnen'."; return; }
        ShowPage(r.Page);
        PinoutText = r.PinText;
        Status = $"Klaar: datasheet + pinout (pagina {r.Page + 1}, via {r.Method}). Controleer en klik Opslaan.";
    }

    void ShowPage(int page)
    {
        if (_pdf == null || page < 0 || page >= _pdfPages) return;
        PinoutPage = page;
        PageLabel = $"pagina {page + 1} / {_pdfPages}";
        PinoutImage = ToBitmap(PinoutService.RenderJpeg(_pdf, page, dpi: 110, maxSide: 1400));
    }

    [RelayCommand]
    void OpenPdf()
    {
        if (_pdf == null) { Status = "Nog geen datasheet geladen."; return; }
        var path = _pdfSource;
        if (path == null || !File.Exists(path))
        {
            path = Path.Combine(Path.GetTempPath(), DatasheetService.SafeName(PartType) + "_datasheet.pdf");
            File.WriteAllBytes(path, _pdf);
        }
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    }

    [RelayCommand] void PrevPage() => ShowPage(PinoutPage - 1);
    [RelayCommand] void NextPage() => ShowPage(PinoutPage + 1);

    [RelayCommand]
    Task ReadPins() => RunAsync("Pinnen aflezen van deze pagina", async ct =>
    {
        if (_pdf == null) return;
        var pdf = _pdf; int page = PinoutPage; var part = PartType; var ai = Ai();
        PinoutText = await Task.Run(() => PinoutService.ReadPinsFromPageAsync(pdf, page, part, ai, ct), ct);
        Status = $"Pinnen gelezen van pagina {page + 1}.";
    });

    // ---------------- save ----------------

    [RelayCommand]
    Task Save() => RunAsync("Opslaan", async ct =>
    {
        if (_excel == null) { Status = "Excel niet geladen (zie Instellingen)."; return; }
        var type = PartType.Trim();
        if (type.Length == 0) { Status = "Type / waarde is leeg."; return; }
        if (!double.TryParse(Aantal.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) || n < 0) { Status = "Aantal is geen getal."; return; }
        double? price = double.TryParse(Prijs.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var p) ? p : null;
        bool add = AddToExisting && _existing != null;
        if (!add && string.IsNullOrWhiteSpace(Kast)) { Status = "Kies een kast/locatie."; return; }

        int row;
        try
        {
            row = _excel.Save(new NewItem
            {
                Kast = Kast, Lade = Lade.Trim(), Vak = Vak.Trim(), Categorie = Categorie.Trim(), Type = type,
                Behuizing = Behuizing.Trim(), Aantal = n, Opmerking = Opmerking.Trim(), Prijs = price,
            }, add ? _existing!.Row : null);
        }
        catch (ExcelService.LockedException ex) { Status = ex.Message; return; }

        // learn the user's category choice for next time
        if (!add && _aiCategory.Length > 0 && Categorie.Trim().Length > 0 && !string.Equals(_aiCategory, Categorie.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            _settings.CategoryMap[_aiCategory] = Categorie.Trim();
            _settings.Save();
        }

        // part folder: datasheet, pinout, photo, info
        var folder = DatasheetService.PartFolder(_settings, type);
        Directory.CreateDirectory(folder);
        bool pdfAlreadyThere = _pdfSource?.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ?? false;
        if (_pdf != null && !pdfAlreadyThere)
            await File.WriteAllBytesAsync(Path.Combine(folder, DatasheetService.SafeName(type) + "_datasheet.pdf"), _pdf, ct);
        if (_pdf != null && PinoutPage >= 0 && !string.IsNullOrWhiteSpace(PinoutText) && !PinoutText.Contains("NO_PINOUT"))
        {
            DatasheetService.RenderPage(_pdf, PinoutPage, Path.Combine(folder, "pinout.png"));
            var body = PinoutText.StartsWith(type)
                ? PinoutText
                : $"{type} — pinout (datasheet pagina {PinoutPage + 1}, automatisch uitgelezen; controleer tegen pinout.png)\n\n{PinoutText}";
            await File.WriteAllTextAsync(Path.Combine(folder, "pinout.txt"), body.TrimEnd() + "\n", ct);
        }
        if (_photoBytes != null)
            await File.WriteAllBytesAsync(Path.Combine(folder, $"foto_{DateTime.Now:yyyyMMdd_HHmmss}.jpg"), _photoBytes, ct);
        _info.Type = type; _info.Category = Categorie; _info.Package = Behuizing;
        DatasheetService.WriteInfo(folder, _info, _pdfSource);

        _excel.Load();
        UpdateExisting();
        Status = (add ? $"Aantal bijgewerkt in rij {row}" : $"Toegevoegd als rij {row}") + $". Map: {folder}";
    });

    [RelayCommand]
    void OpenFolder()
    {
        var folder = string.IsNullOrWhiteSpace(PartType) ? _settings.DatasheetRoot : DatasheetService.PartFolder(_settings, PartType);
        Directory.CreateDirectory(folder);
        Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true });
    }

    [RelayCommand]
    void OpenExcel() => Process.Start(new ProcessStartInfo(_settings.ExcelPath) { UseShellExecute = true });

    [RelayCommand]
    void NewPart()
    {
        PartType = ""; Categorie = ""; Behuizing = ""; Opmerking = ""; Markings = ""; Prijs = ""; Aantal = "1"; ExtraText = "";
        _info = new(); _aiCategory = ""; _photoBytes = null; Photo = null;
        ClearPdf();
        Status = "Klaar voor het volgende onderdeel.";
    }

    // ---------------- settings ----------------

    [RelayCommand]
    void SaveSettings()
    {
        _settings.ExcelPath = ExcelPath.Trim('"', ' ');
        _settings.DatasheetRoot = DatasheetRoot.Trim('"', ' ');
        _settings.Engine = (EngineKind)Engine;
        _settings.OllamaModel = OllamaModel.Trim();
        _settings.ApiKey = ApiKey.Trim();
        _settings.Save();
        LoadExcel();
    }

    partial void OnEngineChanged(int value) { _settings.Engine = (EngineKind)value; _settings.Save(); }

    public async Task ShutdownAsync() => await _camera.DisposeAsync();
}
