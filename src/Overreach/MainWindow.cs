using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Microsoft.Win32;

namespace Overreach;
public sealed class MainWindow : Window
{
    private readonly AppStore store;
    private readonly ServerHost host;
    private readonly ContentControl body = new();
    private readonly TextBlock status = new();
    private readonly TextBlock notice = new();
    private readonly TextBlock codeText = new();
    private readonly TextBlock countdown = new();
    private readonly Dictionary<string, Button> navigation = [];
    private string page = "Overview";
    private string? selected;
    private DateTimeOffset expires;
    private string? codeId;
    private bool exiting, busy;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    // Dark, warm "clay" palette. Ink = primary text (light); Page/Panel/Card = surfaces (dark).
    private static readonly IBrush
        Ink = Brush.Parse("#ECE5DA"), Muted = Brush.Parse("#9A9183"),
        Page = Brush.Parse("#1C1815"), Panel = Brush.Parse("#15110F"), Card = Brush.Parse("#26201A"),
        Line = Brush.Parse("#38302A"), Accent = Brush.Parse("#D3794F"), Gold = Brush.Parse("#E0B589"),
        Hover = Brush.Parse("#2A241D"), Selected = Brush.Parse("#3A2E23"), ButtonSec = Brush.Parse("#2E2720"),
        OnAccent = Brush.Parse("#1A1512"), NavText = Brush.Parse("#C9BEB0");
    public MainWindow(AppStore store, ServerHost host)
    {
        this.store = store; this.host = host;
        Title = "Overreach — a Remote Access MCP"; Width = 1140; Height = 820; MinWidth = 940; MinHeight = 660;
        Background = Page; Foreground = Ink; FontFamily = new FontFamily("Segoe UI"); FontSize = 14; Icon = Icons.Load();
        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("220,*") };
        var sidebar = new DockPanel { Margin = new Thickness(23, 30) };
        var brand = Stack(Text("o /", 34, Gold), Text("Overreach", 29, Ink, true), Text("A Remote Access MCP\nfor this computer.", 13, Brush.Parse("#8F8678")));
        brand.Margin = new Thickness(0, 0, 0, 35); DockPanel.SetDock(brand, Dock.Top); sidebar.Children.Add(brand);
        var footer = Stack(Text("LOCAL NETWORK", 10, Brush.Parse("#8F8678")), Text("HTTPS only · v0.2", 12, Brush.Parse("#8F8678")));
        DockPanel.SetDock(footer, Dock.Bottom); sidebar.Children.Add(footer);
        var nav = new StackPanel { Spacing = 7 };
        foreach (var name in new[] { "Overview", "Shared folders", "Connections", "Server controls", "Jobs", "Activity" })
        {
            var button = Button(name, () => { page = name; Render(); }); button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Left; button.Padding = new Thickness(15, 13); button.Foreground = NavText; button.Background = Brushes.Transparent;
            button.Resources["ButtonForegroundPointerOver"] = Ink;
            button.Resources["ButtonBackgroundPointerOver"] = Hover;
            button.Resources["ButtonForegroundPressed"] = Ink;
            button.Resources["ButtonBackgroundPressed"] = Selected;
            navigation[name] = button; nav.Children.Add(button);
        }
        sidebar.Children.Add(nav); layout.Children.Add(new Border { Background = Panel, Child = sidebar });
        var main = new DockPanel { Margin = new Thickness(36, 26, 36, 22) };
        var top = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        top.Children.Add(Text("SERVER STATUS", 11, Muted)); status.FontSize = 12; Grid.SetColumn(status, 1); top.Children.Add(status);
        top.Margin = new Thickness(0, 0, 0, 25); DockPanel.SetDock(top, Dock.Top); main.Children.Add(top);
        notice.TextWrapping = TextWrapping.Wrap; notice.Foreground = Accent; notice.Margin = new Thickness(0, 14, 0, 0);
        DockPanel.SetDock(notice, Dock.Bottom); main.Children.Add(notice);
        main.Children.Add(new ScrollViewer { Content = body, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled });
        Grid.SetColumn(main, 1); layout.Children.Add(main); Content = layout;
        Closing += async (_, e) => {
            if (exiting) return;
            e.Cancel = true;
            if (store.Snapshot().Settings.CloseToTray && TrayIcon.GetIcons(Application.Current!)?.FirstOrDefault()?.IsVisible == true) { Hide(); }
            else await Quit();
        };
        timer.Tick += (_, _) => {
            if (codeId != null) {
                var remaining = Math.Max(0, (int)Math.Ceiling((expires - DateTimeOffset.UtcNow).TotalSeconds));
                if (!store.HasCode(codeId) || remaining == 0) { codeText.Text = "— — — — — —"; countdown.Text = "Code expired, used, or locked. Generate a new one."; codeId = null; }
                else countdown.Text = $"Expires in {remaining / 60}:{remaining % 60:00} · single use · five attempts";
            }
            status.Text = host.Running ? "●  Server running (HTTPS)" : "○  Server stopped";
        }; timer.Start(); Render();
    }
    private static TextBlock Text(string text, double size = 14, IBrush? brush = null, bool serif = false) => new() { Text = text, FontSize = size, Foreground = brush ?? Ink, TextWrapping = TextWrapping.Wrap, FontFamily = new FontFamily(serif ? "Georgia" : "Segoe UI") };
    private static StackPanel Stack(params Control[] children) { var p = new StackPanel { Spacing = 12 }; foreach (var c in children) p.Children.Add(c); return p; }
    private static StackPanel Row(params Control[] children) { var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 }; foreach (var c in children) p.Children.Add(c); return p; }
    private static Border CardBox(Control child) => new() { Background = Card, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12), Padding = new Thickness(23), Child = child };
    private Button Button(string title, Action action, bool primary = false) => Button(title, () => { action(); return Task.CompletedTask; }, primary);
    private Button Button(string title, Func<Task> action, bool primary = false)
    {
        var b = new Button { Content = title, Padding = new Thickness(16, 11), CornerRadius = new CornerRadius(7), Background = primary ? Accent : ButtonSec, Foreground = primary ? OnAccent : Ink };
        if (primary) { b.Resources["ButtonForegroundPointerOver"] = OnAccent; b.Resources["ButtonBackgroundPointerOver"] = Brush.Parse("#C0663E"); b.Resources["ButtonForegroundPressed"] = OnAccent; b.Resources["ButtonBackgroundPressed"] = Brush.Parse("#C0663E"); }
        else { b.Resources["ButtonForegroundPointerOver"] = Ink; b.Resources["ButtonBackgroundPointerOver"] = Brush.Parse("#3A322B"); b.Resources["ButtonForegroundPressed"] = Ink; b.Resources["ButtonBackgroundPressed"] = Brush.Parse("#3A322B"); }
        b.Click += async (_, _) => { b.IsEnabled = false; try { notice.Text = ""; await action(); } catch (Exception ex) { notice.Text = ex.Message; store.Log("Action failed: " + ex.Message); } finally { b.IsEnabled = true; } }; return b;
    }
    private async Task Copy(string value) { if (Clipboard != null) { await Clipboard.SetTextAsync(value); notice.Text = "Copied to clipboard."; } }
    private Control Heading(string title, string subtitle) => Stack(Text(title, 34, serif: true), Text(subtitle, 14, Muted));
    private void Render()
    {
        foreach (var (name, button) in navigation) { button.Background = name == page ? Selected : Brushes.Transparent; button.Foreground = name == page ? Ink : NavText; }
        status.Text = host.Running ? "●  Server running (HTTPS)" : "○  Server stopped";
        body.Content = page switch { "Shared folders" => FoldersPage(), "Connections" => ConnectionsPage(), "Server controls" => ControlsPage(), "Jobs" => JobsPage(), "Activity" => ActivityPage(), _ => Overview() };
    }
    private Control Overview()
    {
        var s = store.Snapshot();
        var metrics = new Grid { ColumnDefinitions = new ColumnDefinitions("*,18,*,18,*") };
        var numbers = new[] { (s.Settings.Folders.Count.ToString(), "approved folders"), (s.Connections.Count(c => c.Enabled).ToString(), "enabled connections"), ("TLS", "encrypted transport") };
        for (int i = 0; i < numbers.Length; i++) { var card = CardBox(Stack(Text(numbers[i].Item1, 30, serif: true), Text(numbers[i].Item2, 12, Muted))); Grid.SetColumn(card, i * 2); metrics.Children.Add(card); }
        return Stack(Heading("Overview", "Share folders and tools with AI clients you approve."),
            CardBox(Stack(Text(host.Running ? "Server is running." : "Server is stopped.", 24, serif: true), Text("Add a folder, create a connection, then start the server.", brush: Muted), Row(Button(host.Running ? "Stop server" : "Start server", ToggleServer, true), Button("Minimize to tray", () => Hide())), Text(store.Address + "/connect", 14))),
            metrics,
            CardBox(Stack(Text("How pairing works", 22, serif: true), Text("01   Approve folders and create a connection ID here.\n\n02   Export the public certificate and install it on the other PC.\n\n03   Open the connection page there. Enter the ID and your short-lived code.\n\n04   Copy the resulting configuration into your AI client.", brush: Muted), Row(Button("Manage connections", () => { page = "Connections"; Render(); }), Button("Certificate and setup", () => { page = "Server controls"; Render(); }), Button("Set up agents", EnvironmentCheck)))));
    }
    public async Task ToggleServer()
    {
        if (busy) return; busy = true;
        try {
            if (host.Running) await host.StopAsync(); else await host.StartAsync();
            notice.Text = host.Running ? "Server running. Only enabled, paired connections can use MCP." : "Server stopped.";
        } catch (Exception ex) {
            notice.Text = $"Could not start the server: {ex.GetBaseException().Message} If the old server is running, stop it first or choose a different port in Server controls.";
            store.Log(notice.Text);
        } finally { busy = false; Render(); }
    }
    public async Task Quit()
    {
        await host.StopAsync(); exiting = true; timer.Stop();
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Shutdown();
    }
    private Control FoldersPage()
    {
        var panel = Stack(Heading("Shared folders", "The server's maximum permissions. Each connection gets only the access you grant it."),
            Row(Button("+ Add approved folder", AddFolder, true)), Text("Read = list & open  ·  Write = create & overwrite  ·  Full = also delete files", 12, Muted));
        var folders = store.Snapshot().Settings.Folders;
        if (folders.Count == 0) panel.Children.Add(CardBox(Stack(Text("No folders shared yet.", 22, serif: true), Text("Add a local folder to start. No drive is shared automatically.", brush: Muted))));
        foreach (var f in folders)
        {
            var level = PermissionBox(f.Access, false);
            level.SelectionChanged += (_, _) => { store.Edit(s => s.Settings.Folders[s.Settings.Folders.FindIndex(x => PathGuard.Comparer.Equals(x.Path, f.Path))] = f with { Access = (AccessLevel)(level.SelectedIndex + 1) }); notice.Text = "Folder limit saved. Applies to new requests immediately."; };
            panel.Children.Add(CardBox(Stack(Text(Path.GetFileName(f.Path.TrimEnd(Path.DirectorySeparatorChar)) is { Length: > 0 } n ? n : f.Path, 21, serif: true), Text(f.Path, 12, Muted), Row(level, Button("Remove access", () => { store.Edit(s => s.Settings.Folders.RemoveAll(x => x.Path == f.Path)); store.Log("Removed server folder access: " + f.Path); Render(); })))));
        }
        return panel;
    }
    private async Task AddFolder()
    {
        var chosen = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Approve a local folder", AllowMultiple = true });
        foreach (var folder in chosen)
        {
            var path = folder.TryGetLocalPath(); if (path == null) continue;
            if (PathGuard.IsWithin(path, store.DirectoryPath) || PathGuard.IsWithin(store.DirectoryPath, path)) throw new InvalidOperationException("Choose a folder separate from Overreach’s private configuration directory.");
            // Validate path spelling and reparse ancestors before saving it.
            new PathGuard(new AgentSettings { Folders = [new(path, AccessLevel.Read)] }, store.DirectoryPath).Check(path);
            store.Edit(s => { if (!s.Settings.Folders.Any(f => PathGuard.Comparer.Equals(f.Path, path))) s.Settings.Folders.Add(new(path, AccessLevel.Read)); });
        }
        Render();
    }
    private static ComboBox PermissionBox(AccessLevel level, bool includeNone = true) => new() { ItemsSource = includeNone ? new[] { "No access", "Read", "Write", "Full (can delete)" } : new[] { "Read", "Write", "Full (can delete)" }, SelectedIndex = (int)level - (includeNone ? 0 : 1), MinWidth = 165 };
    private Control ConnectionsPage()
    {
        var data = store.Snapshot();
        var panel = Stack(Heading("Connections", "Each connection has its own token, folder permissions, and tool access."));
        var label = new TextBox { Watermark = "Name this device, e.g. Office PC", MinWidth = 240 };
        var id = new TextBox { Text = AppStore.NewId(), MinWidth = 240 };
        panel.Children.Add(CardBox(Stack(Text("Create a connection", 21, serif: true), Row(label, id), Row(Button("Create connection", () => {
            var key = (id.Text ?? "").Trim().ToLowerInvariant();
            store.Edit(s => s.Connections.Add(new Connection { Id = key, Label = string.IsNullOrWhiteSpace(label.Text) ? key : label.Text.Trim() }));
            selected = key; store.Log("Created connection " + key); Render();
        }, true), Button("Randomize ID", () => id.Text = AppStore.NewId())), Text("IDs identify a device. The six-digit code authorizes pairing. A new connection starts with no folder access.", 12, Muted))));
        if (data.Connections.Count == 0) return panel;
        selected ??= data.Connections[0].Id;
        var picker = new ComboBox { ItemsSource = data.Connections.Select(c => $"{c.Label}  /  {c.Id}"), SelectedIndex = data.Connections.FindIndex(c => c.Id == selected), HorizontalAlignment = HorizontalAlignment.Stretch };
        picker.SelectionChanged += (_, _) => { if (picker.SelectedIndex >= 0) { selected = data.Connections[picker.SelectedIndex].Id; codeId = null; Render(); } };
        panel.Children.Add(picker);
        var connection = data.Connections.FirstOrDefault(c => c.Id == selected); if (connection == null) return panel;
        Action<Action<Connection>> edit = action => store.Edit(s => action(s.Connections.Single(c => c.Id == connection.Id)));
        var enabled = new ToggleSwitch { Content = "Connection enabled", IsChecked = connection.Enabled };
        enabled.IsCheckedChanged += (_, _) => { edit(c => c.Enabled = enabled.IsChecked == true); if (enabled.IsChecked != true) store.CancelCode(connection.Id); };
        panel.Children.Add(CardBox(Stack(Text(connection.Label, 24, serif: true), Text(connection.Id, 14, Muted), Text(connection.TokenHash == null ? "Not paired" : $"Paired · last used {connection.LastSeen?.ToLocalTime().ToString("g") ?? "not yet"}", 12, Muted), Row(enabled, Button("Copy ID", () => Copy(connection.Id)), Button("Revoke token", () => { store.Revoke(connection.Id); codeId = null; Render(); })))));
        var durations = new ComboBox { ItemsSource = new[] { "30 seconds", "60 seconds", "3 minutes", "5 minutes" }, SelectedIndex = 1, MinWidth = 140 };
        codeText.FontFamily = new FontFamily("Consolas"); codeText.FontSize = 34; codeText.Foreground = Ink;
        if (codeId != connection.Id) { codeText.Text = "— — — — — —"; countdown.Text = "Generate a code when the other person is ready."; }
        countdown.FontSize = 12; countdown.Foreground = Muted;
        // Detach the live countdown controls from the previous visual tree before reuse.
        if (codeText.Parent is Panel oldCode) oldCode.Children.Remove(codeText);
        if (countdown.Parent is Panel oldCountdown) oldCountdown.Children.Remove(countdown);
        panel.Children.Add(CardBox(Stack(Text("Pair this connection", 22, serif: true), Text("On the other PC, open " + store.Address + "/connect and enter the connection ID.", brush: Muted), Row(durations, Button("Generate code", () => {
            if (!host.Running) throw new InvalidOperationException("Start sharing before generating an authorization code.");
            var result = store.GenerateCode(connection.Id, new[] { 30, 60, 180, 300 }[durations.SelectedIndex]);
            codeId = connection.Id; expires = result.Expires; codeText.Text = result.Code; countdown.Text = "Single-use authorization code";
        }, true), Button("Copy page address", () => Copy(store.Address + "/connect"))), codeText, countdown,
            Text("Generating a code keeps the current token active. Redeeming it replaces that token. Revocation blocks future requests; it cannot undo actions already in progress.", 12, Muted))));
        var grants = Stack(Text("Folder permissions", 22, serif: true), Text("Choose access for this connection. The server’s folder limit always takes precedence.", 12, Muted));
        foreach (var f in data.Settings.Folders)
        {
            var existing = connection.Folders.FirstOrDefault(g => PathGuard.Comparer.Equals(g.Path, f.Path));
            var level = PermissionBox(existing?.Access ?? AccessLevel.None);
            level.SelectionChanged += (_, _) => { edit(c => { c.Folders.RemoveAll(g => PathGuard.Comparer.Equals(g.Path, f.Path)); c.Folders.Add(new(f.Path, (AccessLevel)level.SelectedIndex)); }); notice.Text = "Connection permission saved. Applies to new requests immediately."; };
            grants.Children.Add(Stack(Text(f.Path, 13), Row(level, Text($"Server maximum: {f.Access}", 12, Muted))));
        }
        if (data.Settings.Folders.Count == 0) grants.Children.Add(Text("Add approved folders in Shared folders first.", brush: Muted));
        panel.Children.Add(CardBox(grants));
        panel.Children.Add(CardBox(Stack(Text("Tools for this connection", 22, serif: true), CapabilityControls(connection, edit))));
        return panel;
    }
    private Control CapabilityControls<T>(T current, Action<Action<T>> edit) where T : Capabilities
    {
        var panel = new StackPanel { Spacing = 12 };
        void Add(string title, string description, bool value, Action<T, bool> set, bool windows = false)
        {
            var toggle = new ToggleSwitch { Content = title, IsChecked = value, IsEnabled = !windows || OperatingSystem.IsWindows() };
            toggle.IsCheckedChanged += (_, _) => { edit(s => set(s, toggle.IsChecked == true)); notice.Text = "Tool permission saved. Existing operations may finish."; };
            panel.Children.Add(Stack(toggle, Text(description, 12, Muted)));
        }
        Add("System information", "OS, drives, free space, and processor count.", current.EnableSystemInfo, (c, v) => c.EnableSystemInfo = v);
        Add("Process listing", "Names, process IDs, and memory usage.", current.EnableProcesses, (c, v) => c.EnableProcesses = v);
        Add("Service status", "Query Windows service status.", current.EnableServiceStatus, (c, v) => c.EnableServiceStatus = v, true);
        Add("Service control", "Restart Windows services. Requires service status access and OS permissions.", current.EnableServiceControl, (c, v) => c.EnableServiceControl = v, true);
        Add("PowerShell execution", "Broad access: commands run as your account and can access files OUTSIDE approved folders. Folder restrictions do not contain PowerShell.", current.EnableShell, (c, v) => c.EnableShell = v, true);
        Add("Advanced agents", "Let this connection run Claude Code / Codex / a local agent CLI as background jobs. Full machine access while a job runs. Set up and sign in under Server controls → Advanced agents.", current.EnableAgents, (c, v) => c.EnableAgents = v, true);
        Add("Install tools", "Let this connection install the supported agent CLIs via npm / winget.", current.EnableInstall, (c, v) => c.EnableInstall = v, true);
        return panel;
    }
    private Control ControlsPage()
    {
        var settings = store.Snapshot().Settings;
        var panel = Stack(Heading("Server controls", "Server-wide limits, certificate setup, and app behavior."));
        var port = new NumericUpDown { Minimum = 1024, Maximum = 65535, Value = settings.Port, Width = 120, FormatString = "0" };
        var close = new ToggleSwitch { Content = "Close window to tray", IsChecked = settings.CloseToTray };
        close.IsCheckedChanged += (_, _) => store.Edit(s => s.Settings.CloseToTray = close.IsChecked == true);
        var auto = new ToggleSwitch { Content = "Start sharing when Overreach opens", IsChecked = settings.AutoStartServer };
        auto.IsCheckedChanged += (_, _) => store.Edit(s => s.Settings.AutoStartServer = auto.IsChecked == true);
        panel.Children.Add(CardBox(Stack(Text("App behavior", 22, serif: true), close, auto, Row(Text("HTTPS port", 14), port, Button("Save port", () => {
            if (host.Running) throw new InvalidOperationException("Stop sharing before changing the port.");
            store.Edit(s => s.Settings.Port = (int)(port.Value ?? 8765)); Render();
        })), Text("If the previous Overreach service is using port 8765, stop it or choose another port. Windows may ask you to allow the app on your Private network.", 12, Muted))));
        if (OperatingSystem.IsWindows())
        {
            var startup = new ToggleSwitch { Content = "Open Overreach when I sign in", IsChecked = StartupEnabled() };
            startup.IsCheckedChanged += (_, _) => { if (!OperatingSystem.IsWindows()) return;
                try { using var key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"); if (startup.IsChecked == true) key.SetValue("Overreach", $"\"{Environment.ProcessPath}\" --data-dir \"{store.DirectoryPath}\""); else key.DeleteValue("Overreach", false); notice.Text = "Sign-in preference saved. Keep the app in its current folder."; }
                catch (Exception ex) { notice.Text = ex.Message; }
            };
            panel.Children.Add(CardBox(Stack(startup, Text("Runs as your Windows user after sign-in. Quitting the app stops the server; this is not a Windows service.", 12, Muted))));
        }
        var fingerprint = new SelectableTextBlock { Text = string.Join(" ", Enumerable.Range(0, store.Fingerprint.Length / 4).Select(i => store.Fingerprint.Substring(i * 4, 4))), FontFamily = new FontFamily("Consolas"), FontSize = 13, TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(CardBox(Stack(Text("Certificate and trust", 24, serif: true), Text("Transfer the public certificate through a trusted channel before opening the connection page on a new computer. Compare this SHA-256 fingerprint there.", brush: Muted), fingerprint,
            Row(Button("Export public certificate", ExportCertificate, true), Button("Copy fingerprint", () => Copy(store.Fingerprint)), Button("Renew certificate", () => {
                if (host.Running) throw new InvalidOperationException("Stop the server before renewing the certificate.");
                store.RenewCertificate(); notice.Text = "Certificate renewed with a new key. Export and re-trust it on every paired client."; Render();
            })),
            Text("Windows: open server.cer → Install Certificate → Current User → Place all certificates in the following store → Trusted Root Certification Authorities. Verify the fingerprint before confirming. Never share server.pfx.", 12, Muted),
            Text("Some AI clients use a separate certificate store. The connection page includes a PEM download and client setup notes. No HTTP pairing or certificate bypass is used.", 12, Muted),
            Row(Button("Copy connection page", () => Copy(store.Address + "/connect")), Button("Copy MCP address", () => Copy(store.Address + "/mcp"))))));
        panel.Children.Add(CardBox(Stack(Text("Server capability limits", 22, serif: true), Text("A connection must also enable a capability before it can use it.", 12, Muted), CapabilityControls(settings, edit => store.Edit(s => edit(s.Settings))))));
        if (OperatingSystem.IsWindows())
            panel.Children.Add(CardBox(Stack(Text("Advanced agents", 22, serif: true),
                Text("Run Claude Code or Codex on this PC. Sign in here once, using your subscription — not an API key — then enable “Advanced agents” for a connection. A remote AI can install and run agents, but it cannot sign in for you.", 12, Muted),
                Row(Button("Check environment", EnvironmentCheck, true)))));
        panel.Children.Add(Row(Button("Quit Overreach", Quit)));
        return panel;
    }
    // A command line shown in a monospace box with a Copy button, so the operator can open
    // PowerShell, paste, and press Enter.
    private Control CommandRow(string command)
    {
        var box = new SelectableTextBlock { Text = command, FontFamily = new FontFamily("Consolas"), FontSize = 13, Foreground = Ink, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var border = new Border { Background = Card, BorderBrush = Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 9), Child = box };
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(border);
        var copy = Button("Copy", () => Copy(command)); copy.Margin = new Thickness(8, 0, 0, 0); Grid.SetColumn(copy, 1); grid.Children.Add(copy);
        return grid;
    }
    private async Task AgentSetup(string agent, Window? owner = null)
    {
        string title = agent switch { "claude" => "Claude Code set up", "codex" => "Codex set up", _ => "Local agent set up" };
        var modal = new Window { Title = title, Width = 600, Height = 520, Background = Page, Foreground = Ink, FontFamily = new FontFamily("Segoe UI"), WindowStartupLocation = WindowStartupLocation.CenterOwner, Icon = Icons.Load() };
        var body = new StackPanel { Spacing = 12, Margin = new Thickness(26) };
        body.Children.Add(Text(title, 24, serif: true));
        if (agent is "claude" or "codex")
        {
            string pkg = agent == "claude" ? "@anthropic-ai/claude-code" : "@openai/codex";
            string sub = agent == "claude" ? "your Claude subscription, no API cost" : "your ChatGPT subscription";
            body.Children.Add(Text("Open PowerShell, then paste each line and press Enter. Use Check environment first to see if Node.js is installed.", 13, Muted));
            body.Children.Add(Text("1. Install (npm — needs Node.js)", 12, Muted));
            body.Children.Add(CommandRow($"npm install -g {pkg}"));
            if (agent == "claude") body.Children.Add(Text("Or install Claude Code's native Windows build, which needs no Node — see its docs.", 12, Muted));
            body.Children.Add(Text($"2. Sign in — uses {sub}. A browser opens; approve, then return.", 12, Muted));
            body.Children.Add(CommandRow($"{agent} login"));
            body.Children.Add(Text("3. Verify", 12, Muted));
            body.Children.Add(CommandRow($"{agent} --version"));
            body.Children.Add(Text("Overreach never sees your credentials — the CLI keeps its own session. A remote AI can run tasks once you're signed in, but it cannot sign in for you.", 12, Muted));
        }
        else
        {
            body.Children.Add(Text("Point an agent at a local, OpenAI-compatible model (Ollama, LM Studio, vLLM). Enter a PowerShell command to run for each task; the task text is available as $env:OVERREACH_PROMPT. Experimental.", 13, Muted));
            var cmd = new TextBox { Text = store.Snapshot().Settings.LocalAgentCommand ?? "", Watermark = "e.g.  ollama run llama3 $env:OVERREACH_PROMPT", AcceptsReturn = true, MinHeight = 70, TextWrapping = TextWrapping.Wrap };
            body.Children.Add(cmd);
            body.Children.Add(Button("Save local command", () => { store.Edit(s => s.Settings.LocalAgentCommand = string.IsNullOrWhiteSpace(cmd.Text) ? null : cmd.Text.Trim()); notice.Text = "Local agent command saved."; }, true));
        }
        body.Children.Add(Row(Button("Open PowerShell", OpenPowerShell, true), Button("Close", () => modal.Close())));
        modal.Content = new ScrollViewer { Content = body };
        await modal.ShowDialog(owner ?? this);
    }
    private async Task EnvironmentCheck()
    {
        var modal = new Window { Title = "Advanced agents — environment", Width = 580, Height = 560, Background = Page, Foreground = Ink, FontFamily = new FontFamily("Segoe UI"), WindowStartupLocation = WindowStartupLocation.CenterOwner, Icon = Icons.Load() };
        var results = new TextBlock { Text = "Checking…", FontFamily = new FontFamily("Consolas"), FontSize = 14, Foreground = Ink, TextWrapping = TextWrapping.Wrap };
        async void Refresh() { results.Text = "Checking…"; results.Text = FormatEnv(await ProbeEnv()); }
        var body = new StackPanel { Spacing = 12, Margin = new Thickness(26) };
        body.Children.Add(Text("Advanced agents — environment", 24, serif: true));
        body.Children.Add(Text("Overreach itself needs nothing extra; these are only for the optional agent CLIs.", 12, Muted));
        body.Children.Add(CardBox(results));
        body.Children.Add(Text("npm installs need Node.js. Install it with winget, then install the CLIs. Claude Code also has a native Windows installer that needs no Node; Codex needs Node.", 12, Muted));
        body.Children.Add(CommandRow("winget install -e --id OpenJS.NodeJS.LTS"));
        body.Children.Add(Text("Set up an agent", 12, Muted));
        body.Children.Add(Row(Button("Claude Code set up", () => AgentSetup("claude", modal), true), Button("Codex set up", () => AgentSetup("codex", modal)), Button("Local set up", () => AgentSetup("local", modal))));
        body.Children.Add(Row(Button("Recheck", () => Refresh()), Button("Open PowerShell", OpenPowerShell), Button("Close", () => modal.Close())));
        modal.Content = new ScrollViewer { Content = body };
        Refresh();
        await modal.ShowDialog(this);
    }
    private async Task<Dictionary<string, bool>> ProbeEnv()
    {
        string outp = await RunPwsh("$r=[ordered]@{}; foreach($c in 'winget','node','npm','claude','codex'){$r[$c]=[bool](Get-Command $c -ErrorAction SilentlyContinue)}; $r|ConvertTo-Json -Compress");
        var map = new Dictionary<string, bool>();
        foreach (var k in new[] { "winget", "node", "npm", "claude", "codex" })
            map[k] = outp.Contains($"\"{k}\":true", StringComparison.OrdinalIgnoreCase);
        return map;
    }
    private static string FormatEnv(Dictionary<string, bool> m)
    {
        string Line(string label, string key) => $"{(m[key] ? "✓" : "✗")}  {label}";
        return string.Join("\n", Line("winget", "winget"), Line("Node.js", "node"), Line("npm", "npm"), Line("Claude Code", "claude"), Line("Codex", "codex"));
    }
    private static async Task<string> RunPwsh(string command, int timeoutSeconds = 25)
    {
        try
        {
            using var p = new Process { StartInfo = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true } };
            foreach (var a in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-Command", command }) p.StartInfo.ArgumentList.Add(a);
            p.Start();
            var read = p.StandardOutput.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            try { await p.WaitForExitAsync(cts.Token); } catch { try { p.Kill(true); } catch { } }
            return await read;
        }
        catch (Exception ex) { return "error: " + ex.Message; }
    }
    private void OpenPowerShell()
    {
        try
        {
            var dir = store.Snapshot().Settings.Folders.FirstOrDefault()?.Path ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            Process.Start(new ProcessStartInfo("powershell.exe") { UseShellExecute = true, WorkingDirectory = Directory.Exists(dir) ? dir : Environment.CurrentDirectory });
        }
        catch (Exception ex) { notice.Text = ex.Message; }
    }
    private Control JobsPage()
    {
        var panel = Stack(Heading("Jobs", "Background agent and install jobs for this server session. Stop any of them here — the kill switch outranks the connection that started it."), Row(Button("Refresh", Render)));
        var all = host.Jobs.All().ToArray();
        if (all.Length == 0) { panel.Children.Add(CardBox(Stack(Text("No jobs yet.", 22, serif: true), Text("Jobs appear here when a connection starts an agent or an install.", brush: Muted)))); return panel; }
        foreach (var j in all)
        {
            var running = j.State == JobState.Running;
            var row = Stack(Text(j.Label, 18, serif: true), Text($"{j.Id}  ·  {j.State}  ·  {j.ConnectionId}  ·  started {j.StartedUtc.ToLocalTime():HH:mm:ss}", 12, Muted));
            if (running) row.Children.Add(Button("Stop job", () => { host.Jobs.KillAny(j.Id); store.Log($"Job {j.Id} stopped from the app."); Render(); }));
            panel.Children.Add(CardBox(row));
        }
        return panel;
    }
    private static bool StartupEnabled() { if (!OperatingSystem.IsWindows()) return false; using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"); return k?.GetValue("Overreach") != null; }
    private async Task ExportCertificate()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions { Title = "Export public certificate", SuggestedFileName = "server.cer", DefaultExtension = "cer" });
        if (file == null) return;
        await using var output = await file.OpenWriteAsync(); output.SetLength(0); await output.WriteAsync(await File.ReadAllBytesAsync(store.CertificatePath));
        notice.Text = "Public certificate exported. Verify the SHA-256 fingerprint on the other PC before trusting it.";
    }
    private Control ActivityPage()
    {
        var panel = Stack(Heading("Activity", "Recent activity this session. Tokens, codes, and file contents are never logged. Writes, deletes, and shell runs are also saved to audit.log."), Row(Button("Refresh activity", Render)));
        foreach (var entry in store.Activity()) panel.Children.Add(CardBox(Stack(Text(entry.Time.ToString("HH:mm:ss"), 11, Muted), Text(entry.Message, 13))));
        return panel;
    }
}

