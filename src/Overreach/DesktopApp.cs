using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Styling;
using Avalonia.Media;
namespace Overreach;
public sealed class DesktopApp : Application
{
    public override void Initialize()
    {
        RequestedThemeVariant = ThemeVariant.Dark;
        var theme = new FluentTheme();
        theme.Palettes[ThemeVariant.Dark] = new ColorPaletteResources
        {
            Accent = Color.Parse("#D3794F"),
            RegionColor = Color.Parse("#1C1815"),
            AltHigh = Color.Parse("#26201A")
        };
        Styles.Add(theme);
    }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            var store = new AppStore(Program.DataDirectory);
            var host = new ServerHost(store);
            var window = new MainWindow(store, host);
            desktop.MainWindow = window;
            var tray = new TrayIcon { Icon = Icons.Load(), ToolTipText = "Overreach · MCP server" };
            var menu = new NativeMenu();
            var open = new NativeMenuItem("Open Overreach"); open.Click += (_, _) => { window.Show(); window.WindowState = WindowState.Normal; window.Activate(); };
            var start = new NativeMenuItem("Start / stop server"); start.Click += async (_, _) => await window.ToggleServer();
            var exit = new NativeMenuItem("Quit Overreach"); exit.Click += async (_, _) => await window.Quit();
            menu.Items.Add(open); menu.Items.Add(start); menu.Items.Add(new NativeMenuItemSeparator()); menu.Items.Add(exit);
            tray.Menu = menu; tray.Clicked += (_, _) => { window.Show(); window.Activate(); };
            TrayIcon.SetIcons(this, new TrayIcons { tray });
            desktop.Exit += (_, _) => { host.Dispose(); tray.Dispose(); };
            window.Opened += async (_, _) => { if (store.Snapshot().Settings.AutoStartServer) await window.ToggleServer(); };
        }
        base.OnFrameworkInitializationCompleted();
    }
}
public static class Icons
{
    public static WindowIcon Load() => new(Assembly.GetExecutingAssembly().GetManifestResourceStream("Overreach.Assets.overreach.ico")!);
}
public sealed class StartupErrorApp : Application
{
    public override void Initialize() { Styles.Add(new FluentTheme()); }
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.MainWindow = new Window { Title = "Overreach · could not start", Width = 600, Height = 240, Content = new TextBlock { Text = "Overreach could not open. It may already be running in the tray.\n\n" + string.Join(" ", desktop.Args ?? []), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28) } };
        base.OnFrameworkInitializationCompleted();
    }
}
