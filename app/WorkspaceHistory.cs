using System.IO;
using System.Text.Json;
using DataEnhance.Annotations;

namespace DataEnhance;

internal sealed class WorkspaceHistory
{
    internal sealed record Recent(AnnotationOptions Options, string File);
    public List<Recent> Datasets { get; set; } = [];
    public Dictionary<string, Dictionary<string,string>> Presets { get; set; } = new();
    public List<string> Runs { get; set; } = [];
    private static string Location => Path.Combine(UserStorage.Root, "config", "workspace-v5.json");
    internal static WorkspaceHistory Current { get; private set; } = Load();
    private static WorkspaceHistory Load()
    {
        try
        {
            var history = JsonSerializer.Deserialize<WorkspaceHistory>(File.ReadAllText(Location));
            if (history is { Datasets: not null, Presets: not null, Runs: not null } &&
                history.Datasets.All(d => d?.Options != null && d.File != null)) return history;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException) { }
        return new();
    }
    private readonly System.Windows.Threading.DispatcherTimer _delay = new() { Interval = TimeSpan.FromMilliseconds(450) };
    public WorkspaceHistory() => _delay.Tick += (_, _) => Save();
    internal static void Clear() { Current._delay.Stop(); Current = new(); Current.Save(); }
    internal void Flush() { if (_delay.IsEnabled) Save(); }
    internal void Remember(AnnotationOptions options, string file)
    {
        Datasets.RemoveAll(d => d.Options == options);
        Datasets.Insert(0,new(options,file));
        Datasets = Datasets.Take(10).ToList();
        _delay.Stop();
        _delay.Start();
    }
    internal void Record(string line)
    {
        Runs.Insert(0, $"{DateTime.Now:MM-dd HH:mm}  {line}");
        Runs = Runs.Take(20).ToList();
        Save();
    }
    internal void Save()
    {
        _delay.Stop();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Location)!);
            string temp = Location + "." + Environment.ProcessId + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp,Location,true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        { System.Diagnostics.Trace.WriteLine(e.Message); }
    }
}
