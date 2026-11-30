using System.IO;
using System.Diagnostics;
using System.Security.Principal;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace FolderRelay;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Contains("--manage") && !new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
        {
            try
            {
                var launch = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
                foreach (var argument in e.Args) launch.ArgumentList.Add(argument);
                Process.Start(launch);
                Shutdown();
            }
            catch (System.ComponentModel.Win32Exception error) when (error.NativeErrorCode == 1223) { Shutdown(); }
            catch (Exception error) { MessageBox.Show(error.Message, "FolderRelay", MessageBoxButton.OK, MessageBoxImage.Error); Shutdown(1); }
            return;
        }
        var index = Array.IndexOf(e.Args, "--data");
        var directory = index >= 0 && index + 1 < e.Args.Length ? e.Args[index + 1]
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FolderRelay");
        var store = new ConfigStore(directory);
        var log = new ActivityLog(store.DirectoryPath);
        try
        {
            if (e.Args.Contains("--service") || e.Args.Contains("--run"))
            {
                using var host = Host.CreateDefaultBuilder(e.Args)
                    .UseWindowsService(o => o.ServiceName = "FolderRelay")
                    .ConfigureServices(services => services.AddHostedService(_ => new EngineWorker(store, log))).Build();
                await host.RunAsync(); Shutdown();
            }
            else
            {
                var window = new MainWindow(store, log); MainWindow = window; window.Show();
            }
        }
        catch (Exception error)
        {
            if (!e.Args.Contains("--service")) MessageBox.Show(error.Message, "FolderRelay", MessageBoxButton.OK, MessageBoxImage.Error);
            else log.Write("Error", "Engine startup failed. Check configuration and data directory permissions.", persistent: true);
            Shutdown(1);
        }
    }
}

public sealed class EngineLease : IDisposable
{
    readonly FileStream stream;
    public EngineLease(string directory)
    {
        Directory.CreateDirectory(directory);
        try { stream = new FileStream(Path.Combine(directory, "engine.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException) { throw new InvalidOperationException("An engine or configuration writer is already using this data directory. Stop it before continuing."); }
    }
    public void Dispose() => stream.Dispose();
    public static bool IsRunning(string directory)
    {
        try { using var lease = new EngineLease(directory); return false; }
        catch (InvalidOperationException) { return true; }
    }
}

sealed class EngineWorker(ConfigStore store, ActivityLog log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var lease = new EngineLease(store.DirectoryPath);
        await new TransferEngine(store, log).RunAsync(stoppingToken);
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }
}
