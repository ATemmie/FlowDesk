using System.IO;
using System.Reflection;
using System.Security.Principal;
using System.Text.Json;
using Flow.Core;
using Flow.Desktop;

if (args.Length != 1 || !Path.IsPathFullyQualified(args[0]) || !File.Exists(args[0]) ||
    Path.GetFileName(args[0]) != "FlowDeskQaTransfer.exe") return 2;

var type = typeof(MainWindow).Assembly.GetType("Flow.Desktop.InstalledService", throwOnError: true)!;
const BindingFlags flags = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
object instance = Activator.CreateInstance(type, nonPublic: true)!;
await using var owner = (IAsyncDisposable)instance;
var apply = type.GetMethod("ApplyAsync", flags)!;
var clear = type.GetMethod("ClearAsync", flags)!;
var count = type.GetProperty("AppliedCount", flags)!;
void Say(object value) => Console.WriteLine(JsonSerializer.Serialize(value));
async Task Execute(MethodInfo method, params object?[] arguments)
{
    var result = method.Invoke(instance, arguments);
    if (result is Task task) await task;
    else if (result is ValueTask valueTask) await valueTask;
}
bool elevated = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
Say(new { state = "READY", available = type.GetProperty("Available", flags)!.GetValue(null), elevated });
while (await Console.In.ReadLineAsync() is { } action)
{
    try
    {
        if (action == "SET")
        {
            var testRule = new AppLimit(args[0], 384 * 1024, 192 * 1024);
            await Execute(apply, new[] { testRule }, CancellationToken.None);
        }
        else if (action == "CLEAR")
        {
            await Execute(clear);
        }
        else if (action == "STOP")
        {
            Say(new { state = "STOPPED", count = count.GetValue(instance) });
            break;
        }
        else throw new ArgumentException("Unexpected command");
        Say(new { state = "OK", count = count.GetValue(instance) });
    }
    catch (Exception ex)
    {
        while (ex is TargetInvocationException && ex.InnerException is not null) ex = ex.InnerException;
        Say(new { state = "ERROR", message = ex.Message });
    }
}
return 0;
