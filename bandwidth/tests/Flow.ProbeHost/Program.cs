using System.Text.Json;
using System.Net;
using Flow.Core;

bool useWindowsUpstream = args.Contains("--windows-upstream");
var ports = args.Where(arg => arg != "--windows-upstream").ToArray();
if (ports.Length > 1 || (ports.Length == 1 && !int.TryParse(ports[0], out _)))
{
    Console.Error.WriteLine("Usage: Flow.ProbeHost [port]");
    return 2;
}

var port = ports.Length == 0 ? 0 : int.Parse(ports[0]);
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
await using var engine = new ProxyEngine(useWindowsUpstream ? WebRequest.GetSystemWebProxy() : null);
engine.Start(port);

void Report(string state) =>
    Console.WriteLine(JsonSerializer.Serialize(new {
        state, engine.Port, engine.Running, engine.Paused, engine.Connections
    }, json));

Report("READY");
while (await Console.In.ReadLineAsync() is { } line)
{
    try
    {
        var command = JsonSerializer.Deserialize<Command>(line, json)
            ?? throw new InvalidDataException("Missing command.");
        switch (command.Action)
        {
            case "rules":
                engine.SetRules(command.Rules ?? throw new InvalidDataException("Missing rules."));
                break;
            case "pause":
                engine.Paused = true;
                break;
            case "resume":
                engine.Paused = false;
                break;
            case "status":
                break;
            case "traffic":
                var counters = engine.Traffic.Select(entry => {
                    var bytes = entry.Value.Read();
                    return new { path = entry.Key, bytes.Download, bytes.Upload };
                }).ToArray();
                Console.WriteLine(JsonSerializer.Serialize(new { state = "OK", counters }, json));
                continue;
            case "stop":
                await engine.StopAsync();
                Report("STOPPED");
                return 0;
            default:
                throw new InvalidDataException("Unknown command.");
        }
        Report("OK");
    }
    catch (Exception ex)
    {
        Console.WriteLine(JsonSerializer.Serialize(new { state = "ERROR", message = ex.Message }, json));
    }
}
await engine.StopAsync();
return 0;

record Command(string Action, AppLimit[]? Rules = null);
