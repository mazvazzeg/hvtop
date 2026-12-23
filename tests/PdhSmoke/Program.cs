global using System.Diagnostics;
global using System.Runtime.InteropServices;
using hvtop.Native;

// Run on a Windows machine with English Processor performance counters.
const string cpu = @"\Processor(*)\% Processor Time";
(string Name, string Path)[] specs =
[
    ("cpu", cpu),
    ("alias", cpu),
    ("missing", @"\hvtop missing object(*)\missing counter")
];
using var reader = new PdhWildcardReader();
reader.Register(specs);
reader.Collect(true);
foreach (var refresh in new[] { false, false, true, false })
{
    Thread.Sleep(500);
    var started = Stopwatch.GetTimestamp();
    reader.Collect(refresh);
    var elapsed = Stopwatch.GetElapsedTime(started);
    var sample = reader.ReadMany(specs, name => name);
    if (!sample["cpu"].Values.TryGetValue("_Total", out var value) || !double.IsFinite(value))
        throw new Exception("Missing CPU rate after warm-up or rescan.");
    if (sample["alias"].Values["_Total"] != value || sample["missing"].Values.Count != 0)
        throw new Exception("Duplicate or unavailable counter handling failed.");
    var merged = reader.ReadMany(specs, _ => "all")["cpu"];
    if (merged.InstanceCounts["all"] != sample["cpu"].InstanceCounts.Count ||
        merged.Values["all"] != sample["cpu"].Values.Values.Sum())
        throw new Exception("Reaggregation changed the raw readings.");
    Console.WriteLine($"refresh={refresh} collect={elapsed.TotalMilliseconds:F2}ms CPU={value:F2}%");
}
