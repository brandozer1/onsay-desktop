// ServiceSetup.cs - puts the service in Windows' list of services and takes it out, for the installer (setup.iss) and
// build.ps1 -Install. Needs admin. Its path is quoted, so a folder with spaces like Program Files can't be misread.
//
// 1. Install()     adds it to start with Windows, as LocalSystem, or updates it if it is there, and starts it. 0 when done
// 2. Uninstall()   stops and removes it. 0 when done or when it wasn't there
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace Onsay.Service;

static class ServiceSetup
{
    public const string ServiceName = "OnsayService";
    const string DisplayName = "Onsay";
    const string Description = "Runs Onsay's abilities that need admin, which record what goes in and out of programs on this computer.";
    static readonly TimeSpan StateChangeWait = TimeSpan.FromSeconds(30);

    // 1.
    public static int Install()
    {
        var programPath = $"\"{System.Reflection.Assembly.GetExecutingAssembly().Location}\"";
        var manager = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
        if (manager == IntPtr.Zero) return Fail("Windows didn't let this change its services. Run it as admin");
        try
        {
            var service = OpenService(manager, ServiceName, SERVICE_ALL_ACCESS);
            if (service == IntPtr.Zero)
            {
                service = CreateService(manager, ServiceName, DisplayName, SERVICE_ALL_ACCESS, SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START,
                    SERVICE_ERROR_NORMAL, programPath, null, IntPtr.Zero, null, null, null);
                if (service == IntPtr.Zero) return Fail("The service wasn't added");
            }
            else if (!ChangeServiceConfig(service, SERVICE_NO_CHANGE, SERVICE_AUTO_START, SERVICE_NO_CHANGE, programPath, null, IntPtr.Zero, null, null, null, DisplayName))
            {
                CloseServiceHandle(service);
                return Fail("The service wasn't updated");
            }
            var description = new SERVICE_DESCRIPTION { Description = Description };
            ChangeServiceConfig2(service, SERVICE_CONFIG_DESCRIPTION, ref description);
            CloseServiceHandle(service);
        }
        finally
        {
            CloseServiceHandle(manager);
        }
        using var controller = new ServiceController(ServiceName);
        if (controller.Status != ServiceControllerStatus.Running) controller.Start();
        controller.WaitForStatus(ServiceControllerStatus.Running, StateChangeWait);
        Console.WriteLine("Onsay's service is installed and running.");
        return 0;
    }

    // 2.
    public static int Uninstall()
    {
        if (!ServiceController.GetServices().Any(service => service.ServiceName == ServiceName)) return 0;
        using (var controller = new ServiceController(ServiceName))
        {
            if (controller.Status != ServiceControllerStatus.Stopped)
            {
                controller.Stop();
                controller.WaitForStatus(ServiceControllerStatus.Stopped, StateChangeWait);
            }
        }
        var manager = OpenSCManager(null, null, SC_MANAGER_ALL_ACCESS);
        if (manager == IntPtr.Zero) return Fail("Windows didn't let this change its services. Run it as admin");
        var service = OpenService(manager, ServiceName, SERVICE_ALL_ACCESS);
        var isRemoved = service != IntPtr.Zero && DeleteService(service);
        CloseServiceHandle(service);
        CloseServiceHandle(manager);
        if (!isRemoved) return Fail("The service wasn't removed");
        Console.WriteLine("Onsay's service is removed.");
        return 0;
    }

    static int Fail(string reason)
    {
        Console.Error.WriteLine($"{reason}: {new Win32Exception(Marshal.GetLastWin32Error()).Message}");
        return 1;
    }

    ////////// WINDOWS' SERVICE CALLS //////////

    const uint SC_MANAGER_ALL_ACCESS = 0xF003F;
    const uint SERVICE_ALL_ACCESS = 0xF01FF;
    const uint SERVICE_WIN32_OWN_PROCESS = 0x10;
    const uint SERVICE_AUTO_START = 2;
    const uint SERVICE_ERROR_NORMAL = 1;
    const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    const uint SERVICE_CONFIG_DESCRIPTION = 1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SERVICE_DESCRIPTION
    {
        public string Description;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenSCManager(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr OpenService(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateService(IntPtr manager, string name, string displayName, uint access, uint serviceType, uint startType,
        uint errorControl, string programPath, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool ChangeServiceConfig(IntPtr service, uint serviceType, uint startType, uint errorControl, string programPath,
        string? loadOrderGroup, IntPtr tagId, string? dependencies, string? account, string? password, string displayName);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool ChangeServiceConfig2(IntPtr service, uint infoLevel, ref SERVICE_DESCRIPTION info);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll")]
    static extern bool CloseServiceHandle(IntPtr handle);
}
