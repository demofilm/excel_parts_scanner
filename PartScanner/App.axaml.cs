using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using PartScanner.ViewModels;
using PartScanner.Views;

namespace PartScanner;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainViewModel();
            desktop.MainWindow = new MainWindow { DataContext = vm };
            // "Open with" / command line: PartScanner.exe foto.jpg [datasheet.pdf]
            foreach (var arg in desktop.Args ?? [])
            {
                if (!System.IO.File.Exists(arg)) continue;
                if (arg.EndsWith(".pdf", System.StringComparison.OrdinalIgnoreCase)) _ = vm.LoadPdfFile(arg);
                else vm.LoadPhoto(System.IO.File.ReadAllBytes(arg));
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}