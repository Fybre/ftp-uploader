using System.ServiceProcess;

namespace FolderRelay;

public sealed record RunControlState(bool RunStandalone, bool StopStandalone, bool StartService, bool StopService)
{
    public static RunControlState From(bool standaloneRunning, bool engineInUse, ServiceControllerStatus? service,
        bool canStopService, bool startingStandalone = false, bool stoppingStandalone = false, bool serviceBusy = false)
    {
        if (startingStandalone || stoppingStandalone || serviceBusy) return new(false, false, false, false);
        var serviceStopped = service == ServiceControllerStatus.Stopped;
        return new(
            !standaloneRunning && !engineInUse && (service == null || serviceStopped),
            standaloneRunning,
            serviceStopped && !standaloneRunning && !engineInUse,
            canStopService && (service is ServiceControllerStatus.Running or ServiceControllerStatus.Paused) && !standaloneRunning);
    }
}
