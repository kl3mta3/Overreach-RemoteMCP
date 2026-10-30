using Avalonia;
namespace Overreach;
public static class Program
{
    public static string DataDirectory { get; private set; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Overreach");
    [STAThread]
    public static void Main(string[] args)
    {
        var index = Array.IndexOf(args, "--data-dir");
        if (index >= 0 && index + 1 < args.Length) DataDirectory = Path.GetFullPath(args[index + 1]);
        Directory.CreateDirectory(DataDirectory);
        try
        {
            using var instance = new FileStream(Path.Combine(DataDirectory, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            if (args.Contains("--self-test")) { SelfTests.Run().GetAwaiter().GetResult(); return; }
            if (args.Contains("--serve"))
            {
                var store = new AppStore(DataDirectory);
                using var host = new ServerHost(store);
                host.StartAsync().GetAwaiter().GetResult();
                host.Application!.WaitForShutdownAsync().GetAwaiter().GetResult();
                return;
            }
            AppBuilder.Configure<DesktopApp>().UsePlatformDetect().LogToTrace().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            File.WriteAllText(Path.Combine(DataDirectory, "startup-error.txt"), ex.ToString());
            if (args.Contains("--self-test") || args.Contains("--serve")) throw;
            AppBuilder.Configure<StartupErrorApp>().UsePlatformDetect().StartWithClassicDesktopLifetime([ex.Message]);
        }
    }
}
