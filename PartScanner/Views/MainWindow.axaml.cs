using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PartScanner.ViewModels;

namespace PartScanner.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddHandler(DragDrop.DropEvent, OnDrop);
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = DragDropEffects.Copy);
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Closing += async (_, _) => { if (DataContext is MainViewModel vm) await vm.ShutdownAsync(); };
    }

    MainViewModel Vm => (MainViewModel)DataContext!;

    static readonly string[] ImageExt = [".jpg", ".jpeg", ".png", ".bmp", ".webp", ".gif"];

    async Task OpenPath(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".pdf") await Vm.LoadPdfFile(path);
        else if (ImageExt.Contains(ext)) Vm.LoadPhoto(await File.ReadAllBytesAsync(path));
    }

    async void OnDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files == null) return;
        foreach (var f in files)
            if (f.TryGetLocalPath() is { } p) await OpenPath(p);
    }

    void OnKeyDown(object? sender, KeyEventArgs e)
    {
        bool typing = FocusManager?.GetFocusedElement() is TextBox or AutoCompleteBox;
        if (e.Key == Key.Space && !typing) { Vm.CaptureCommand.Execute(null); e.Handled = true; }
        else if (e.Key == Key.V && e.KeyModifiers == KeyModifiers.Control && !typing) { Paste_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }

    async void OpenPhoto_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Foto van onderdeel",
            FileTypeFilter = [new FilePickerFileType("Afbeeldingen") { Patterns = ImageExt.Select(x => "*" + x).ToList() }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } p) await OpenPath(p);
    }

    async void OpenPdf_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Datasheet (PDF)",
            FileTypeFilter = [new FilePickerFileType("PDF") { Patterns = ["*.pdf"] }],
        });
        if (files.FirstOrDefault()?.TryGetLocalPath() is { } p) await OpenPath(p);
    }

    async void Paste_Click(object? sender, RoutedEventArgs e)
    {
        var cb = Clipboard;
        if (cb == null) return;
        // image copied from a browser / Google Lens / snipping tool
        var bmp = await cb.TryGetBitmapAsync();
        if (bmp != null)
        {
            using var ms = new MemoryStream();
            bmp.Save(ms);
            Vm.LoadPhoto(ms.ToArray());
            return;
        }
        // a file copied in Explorer
        var files = await cb.TryGetFilesAsync();
        if (files?.FirstOrDefault()?.TryGetLocalPath() is { } p) { await OpenPath(p); return; }
        // text (e.g. Google Lens "copy text") goes into the hint box
        var text = await cb.TryGetTextAsync();
        if (!string.IsNullOrWhiteSpace(text)) Vm.ExtraText = text;
    }
}
