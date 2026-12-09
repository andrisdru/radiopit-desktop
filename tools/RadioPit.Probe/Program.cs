// Dev probe: play a stream through the real pipeline for N seconds and print what happened.
// usage: RadioPit.Probe <url> [shared|exclusive] [seconds]
using RadioPit.Audio;
using RadioPit.Core.Security;
using RadioPit.Core.Playback;
using RadioPit.Platform.Windows;

if (args[0] == "--store-key")
{
    // Dev helper: store a key from a file into the app's DPAPI key store (keeps it out of UI automation logs).
    var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RadioPitDesktop");
    new DpapiKeyStore(System.IO.Path.Combine(dir, "key.bin")).Save(File.ReadAllText(args[1]).Trim());
    Console.WriteLine("stored");
    return;
}
var url = args[0];
var exclusive = args.Length > 1 && args[1] == "exclusive";
var secs = args.Length > 2 ? int.Parse(args[2]) : 8;
RadioPit.Core.Log.Init(System.IO.Path.Combine(System.IO.Path.GetTempPath(), "radiopit-probe.log"));
var factory = new WasapiSinkFactory();
foreach (var d in factory.ListDevices()) Console.WriteLine($"device: {(d.IsDefault ? "*" : " ")} {d.Name}");
var resolver = new StreamResolver(Http.CreateUntrustedClient());
var resolved = await resolver.ResolveAsync(url, default);
Console.WriteLine($"resolved: {resolved.Uri} hls={resolved.IsHls}");
using var engine = new AudioEngine();
engine.StateChanged += (e, m) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss.fff}] {e} {m}");
engine.PathNegotiated += p => Console.WriteLine($"path: source={p.Source} device={p.Device.Describe()} exclusive={p.Exclusive} bitperfect={p.BitPerfect} note={p.Note}");
engine.IcyTitle += t => Console.WriteLine($"title: {t}");
var sink = factory.Create(null, exclusive);
sink.Volume = 0.15f;
engine.Play(resolved.Uri, sink, resolved.IsHls, exclusive);
var an = new SpectrumAnalyzer(16);
for (var i = 0; i < secs * 2; i++)
{
    await Task.Delay(500);
    var bars = an.Compute(sink.Tap);
    Console.WriteLine($"played={sink.HasPlayed} viz=[{string.Join("", bars.Select(b => " .:-=+*#%@"[(int)(b * 9.99)]))}] {engine.TrackInfo()}");
}
Console.WriteLine($"truncation={sink.TruncationDetected}");
engine.Stop();
