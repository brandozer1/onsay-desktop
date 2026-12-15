// AbilityRunner.cs - starts and stops ability programs and hands on each line they write. The one piece Onsay.exe and
// OnsayService.exe share (desktop/service/): the app runs the abilities that need the person's desktop, the service the
// ones that need admin, each with a AbilityRunner of its own. An ability is its own program, abilities\<name>\<name>.exe beside
// them (desktop/abilities/), with everything it needs in its own folder, and says in its .csproj which it needs: RunsAs
// admin, or nothing for the person's desktop. Nothing here knows any one ability.
//
// 1. InstalledAbility.All(abilitiesFolder)   every ability there: its name, title, description, what it runs as and its program
// 2. new AbilityRunner(abilitiesFolder, runsAs, onLine, onChanged, log, environment)
//    Apply(wanted)                      starts the abilities of its kind in wanted, name -> arguments, and stops the rest.
//                                       An ability that ends by itself is started again after RestartDelay
//    IsRunning(name), Running           whether one is running, and which are
//    Hand(line)                         writes one event to every running ability's input, for the ones it is for
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Onsay.Hosting;

enum RunsAs { Person, Admin }

sealed class InstalledAbility
{
    public InstalledAbility(string name, string title, string description, RunsAs runsAs, string programPath) =>
        (Name, Title, Description, RunsAs, ProgramPath) = (name, title, description, runsAs, programPath);
    public string Name { get; }
    public string Title { get; }
    public string Description { get; }
    public RunsAs RunsAs { get; }
    public string ProgramPath { get; }

    // 1. Title and description are the program's own (AssemblyTitle and Description), RunsAs its AssemblyMetadata.
    public static List<InstalledAbility> All(string abilitiesFolder)
    {
        if (!Directory.Exists(abilitiesFolder)) return new();
        return Directory.GetDirectories(abilitiesFolder)
            .Select(folder => Path.Combine(folder, Path.GetFileName(folder) + ".exe"))
            .Where(File.Exists)
            .Select(programPath =>
            {
                var programInfo = FileVersionInfo.GetVersionInfo(programPath);
                var name = Path.GetFileNameWithoutExtension(programPath);
                var title = programInfo.FileDescription is { Length: > 0 } given ? given : name;
                return new InstalledAbility(name, title, programInfo.Comments ?? "", RunsAsOf(programPath), programPath);
            })
            .OrderBy(ability => ability.Title)
            .ToList();
    }

    static readonly Dictionary<string, RunsAs> runsAsByProgram = new();

    // Read without running it or loading its code, once per program.
    static RunsAs RunsAsOf(string programPath)
    {
        lock (runsAsByProgram)
        {
            if (runsAsByProgram.TryGetValue(programPath, out var known)) return known;
            var runsAs = RunsAs.Person;
            try
            {
                var metadata = Assembly.ReflectionOnlyLoadFrom(programPath).GetCustomAttributesData()
                    .Where(attribute => attribute.AttributeType.FullName == typeof(AssemblyMetadataAttribute).FullName)
                    .Select(attribute => (Key: attribute.ConstructorArguments[0].Value as string, Value: attribute.ConstructorArguments[1].Value as string));
                if (metadata.Any(entry => entry.Key == "RunsAs" && entry.Value == "admin")) runsAs = RunsAs.Admin;
            }
            catch (Exception) { }
            return runsAsByProgram[programPath] = runsAs;
        }
    }
}

sealed class AbilityRunner
{
    static readonly TimeSpan RestartDelay = TimeSpan.FromSeconds(10);

    readonly string abilitiesFolder;
    readonly RunsAs runsAs;
    readonly Action<string, string> onLine;   // the ability's name, the line it wrote
    readonly Action onChanged;
    readonly Action<string> log;
    readonly IDictionary<string, string> environment;
    readonly Dictionary<string, (Process Program, string Arguments)> running = new();
    Dictionary<string, List<string>> wanted = new();

    // 2.
    public AbilityRunner(string abilitiesFolder, RunsAs runsAs, Action<string, string> onLine, Action onChanged, Action<string> log, IDictionary<string, string> environment)
    {
        this.abilitiesFolder = abilitiesFolder;
        this.runsAs = runsAs;
        this.onLine = onLine;
        this.onChanged = onChanged;
        this.log = log;
        this.environment = environment;
    }

    // 2.
    public void Apply(Dictionary<string, List<string>> wantedNow)
    {
        lock (running)
        {
            wanted = wantedNow;
            foreach (var ability in InstalledAbility.All(abilitiesFolder).Where(ability => ability.RunsAs == runsAs))
            {
                var arguments = wanted.TryGetValue(ability.Name, out var given) ? string.Join(" ", given.Select(QuoteArgument)) : null;
                if (running.TryGetValue(ability.Name, out var current) && current.Arguments != arguments) StopAbility(ability.Name);
                if (arguments is not null && !running.ContainsKey(ability.Name)) StartAbility(ability, arguments);
            }
        }
    }

    // 2.
    public bool IsRunning(string name)
    {
        lock (running) return running.ContainsKey(name);
    }

    // 2.
    public List<string> Running
    {
        get { lock (running) return running.Keys.ToList(); }
    }

    // 2. Written as UTF-8 bytes: .NET Framework can't set a program's input encoding.
    public void Hand(string line)
    {
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        lock (running)
        {
            foreach (var (program, _) in running.Values)
            {
                try
                {
                    program.StandardInput.BaseStream.Write(bytes, 0, bytes.Length);
                    program.StandardInput.BaseStream.Flush();
                }
                catch (Exception) { }
            }
        }
    }

    static string QuoteArgument(string argument) => $"\"{argument.TrimEnd('\\')}\"";

    // Its input is kept open: an ability ends when it closes, so none outlives what started it.
    void StartAbility(InstalledAbility ability, string arguments)
    {
        var program = new Process
        {
            StartInfo = new ProcessStartInfo(ability.ProgramPath, arguments)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            },
            EnableRaisingEvents = true,
        };
        foreach (var variable in environment) program.StartInfo.EnvironmentVariables[variable.Key] = variable.Value;
        program.OutputDataReceived += (_, written) => { if (written.Data is { Length: > 0 } line) onLine(ability.Name, line); };
        program.ErrorDataReceived += (_, written) => { if (written.Data is { Length: > 0 } line) log($"{ability.Name} ability: {line}"); };
        program.Exited += (_, _) => RestartIfEnded(ability.Name, program);
        try
        {
            program.Start();
        }
        catch (Exception error)
        {
            log($"The {ability.Name} ability didn't start: {error.Message}");
            return;
        }
        EndsWithThis(program);
        program.BeginOutputReadLine();
        program.BeginErrorReadLine();
        running[ability.Name] = (program, arguments);
        onChanged();
    }

    void StopAbility(string name)
    {
        var (program, _) = running[name];
        running.Remove(name);
        try { program.Kill(); } catch (Exception) { }
        program.Dispose();
        onChanged();
    }

    void RestartIfEnded(string name, Process program)
    {
        lock (running)
        {
            if (!running.TryGetValue(name, out var current) || current.Program != program) return;
            log($"The {name} ability ended by itself");
            running.Remove(name);
        }
        onChanged();
        Task.Delay(RestartDelay).ContinueWith(_ => Apply(wanted));
    }

    ////////// ENDING WITH THIS PROGRAM //////////

    // A job Windows closes when this program ends, even by a crash, ending every ability in it.
    static readonly IntPtr EndingJob = CreateJobObject(IntPtr.Zero, null);

    static void EndsWithThis(Process process)
    {
        var limits = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION { LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE | JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK };
        SetInformationJobObject(EndingJob, JobObjectExtendedLimitInformation, ref limits, (uint)Marshal.SizeOf(limits));
        AssignProcessToJobObject(EndingJob, process.Handle);
    }

    const int JobObjectExtendedLimitInformation = 9;
    const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    const uint JOB_OBJECT_LIMIT_SILENT_BREAKAWAY_OK = 0x1000;

    [StructLayout(LayoutKind.Sequential)]
    struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass, SchedulingClass;
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
        public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateJobObject(IntPtr attributes, string? name);

    [DllImport("kernel32.dll")]
    static extern bool SetInformationJobObject(IntPtr job, int kind, ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION info, uint size);

    [DllImport("kernel32.dll")]
    static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
}
