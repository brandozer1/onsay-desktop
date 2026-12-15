// Program.cs - OnsayService.exe, Onsay's Windows service. It runs as LocalSystem, so the abilities it runs have admin, and
// passes what they record to Onsay.exe (AdminAbilities.cs). The installer puts it in place with --install (ServiceSetup.cs).
//
// OnsayService.exe               run by Windows as the service
// OnsayService.exe --console     the same in a terminal, as admin, to try it without installing it
// OnsayService.exe --install     installs it to start with Windows and starts it. --uninstall stops and removes it
using System.ServiceProcess;

namespace Onsay.Service;

static class Program
{
    static int Main(string[] args)
    {
        if (args.Contains("--install")) return ServiceSetup.Install();
        if (args.Contains("--uninstall")) return ServiceSetup.Uninstall();
        if (args.Contains("--console"))
        {
            AdminAbilities.Start();
            Console.WriteLine("Onsay's service is running in this window. Press Enter to stop it.");
            Console.ReadLine();
            AdminAbilities.Stop();
            return 0;
        }
        ServiceBase.Run(new OnsayService());
        return 0;
    }
}

sealed class OnsayService : ServiceBase
{
    public OnsayService() => ServiceName = ServiceSetup.ServiceName;

    protected override void OnStart(string[] args) => AdminAbilities.Start();

    protected override void OnStop() => AdminAbilities.Stop();
}
