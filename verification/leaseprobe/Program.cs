using System.Text.Json;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Flow.Desktop;

internal static class Program
{
    static void Assert(bool test, string message)
    {
        if (!test) throw new Exception(message);
    }

    static readonly List<string> passed = [];
    static void Check(string label, Action test)
    {
        test();
        passed.Add(label);
        Console.WriteLine("PASS " + label);
    }

    static void Throws(Action action)
    {
        try { action(); }
        catch { return; }
        throw new Exception("Expected the operation to refuse or report an error");
    }

    public static int Main(string[] args)
    {
        if (args is ["--private-hive", var folder]) return PrivateWinInetProbe.Run(folder);
        if (args is ["--fake-guard", var token, var settingsFile, var journal])
            return SystemProxyLease.RunGuard(token, new FileSettings(settingsFile), journal);
        var direct = new ProxySnapshot(1, "", "", "");
        var manual = new ProxySnapshot(3, "http=127.0.0.1:21010;https=127.0.0.1:21011", "*.internal.example;<local>", "");
        const int port = 24202;
        try
        {
            foreach (var original in new[] { direct, manual })
            {
                Check($"attach-release-{original.Flags}", () => {
                    var store = new FakeSettings(original);
                    var lease = new ProxyTakeover(store, original, port);
                    lease.Attach();
                    Assert(lease.IsCurrent(), "Attached lease not recognized");
                    Assert(store.Value.Server.Contains(port.ToString()), "Wrong listener address");
                    Assert((store.Value.Flags & 2) != 0, "Manual proxy flag not set");
                    Assert(store.Value.Bypass == original.Bypass && store.Value.Pac == original.Pac,
                        "Unrelated options changed");
                    lease.Release();
                    Assert(store.Value == original, "Original routing was not restored");
                });
            }
            foreach (int autoFlag in new[] { 4, 8, 12 })
                Check($"active-PAC-WPAD-refused-{autoFlag}", () => {
                    var original = manual with { Flags = 3 | autoFlag, Pac = "https://settings.example/config.pac" };
                    var store = new FakeSettings(original);
                    Throws(() => new ProxyTakeover(store, original, port).Attach());
                    Assert(store.WriteCount == 0 && store.Value == original, "Automatic setup was overwritten");
                });

            Check("changed-before-attachment", () => {
                var store = new FakeSettings(manual);
                var lease = new ProxyTakeover(store, manual, port);
                var changed = manual with { Server = "other.example:8888" };
                store.Value = changed;
                Throws(lease.Attach);
                Assert(store.WriteCount == 0 && store.Value == changed, "Overwrote a concurrent external change");
            });
            foreach (string kind in new[] { "server", "flags" })
                Check("user-change-" + kind, () => {
                    var store = new FakeSettings(manual);
                    var lease = new ProxyTakeover(store, manual, port);
                    lease.Attach();
                    var changed = kind == "server" ? store.Value with { Server = "new.example:9090" } :
                        store.Value with { Flags = 5, Pac = "https://example.net/new.pac" };
                    store.Value = changed;
                    Assert(!lease.IsCurrent(), "A changed Windows route was treated as our own");
                    int writes = store.WriteCount;
                    lease.Release();
                    Assert(store.Value == changed && store.WriteCount == writes, "User's new routing was overwritten");
                });
            Check("passive-PAC-and-bypass-preserved", () => {
                var store = new FakeSettings(manual);
                var lease = new ProxyTakeover(store, manual, port);
                lease.Attach();
                store.Value = store.Value with { Pac = "http://inactive.test/manual.pac", Bypass = "new.example" };
                Assert(lease.IsCurrent(), "Unrelated option was mistaken for a change of ownership");
                lease.Release();
                Assert(store.Value == manual with { Pac = "http://inactive.test/manual.pac", Bypass = "new.example" },
                    "User's edited bypass or inactive PAC was lost");
            });
            Check("restore-failure-can-retry", () => {
                var store = new FakeSettings(direct);
                var lease = new ProxyTakeover(store, direct, port);
                lease.Attach();
                store.FailNextWrite = true;
                Throws(lease.Release);
                Assert(lease.IsCurrent(), "A failed restore dropped lease ownership");
                lease.Release();
                Assert(store.Value == direct, "Retry did not restore after transient write error");
            });
            Check("fixed-upstream-and-bypass", () => {
                var frozen = new FrozenProxy(manual);
                var http = new Uri("http://public.example/a");
                var https = new Uri("https://public.example/a");
                Assert(!frozen.IsBypassed(http) && frozen.GetProxy(http)?.Port == 21010, "HTTP upstream lost");
                Assert(!frozen.IsBypassed(https) && frozen.GetProxy(https)?.Port == 21011, "HTTPS upstream lost");
                Assert(frozen.IsBypassed(new Uri("http://host.internal.example/")), "Wildcard bypass lost");
                Assert(frozen.IsBypassed(new Uri("http://intranet/")), "<local> bypass lost");
                Assert(!frozen.IsBypassed(new Uri("http://evilinternal.example/")), "Wildcard bypass too broad");
                var plain = new FrozenProxy(direct);
                Assert(plain.IsBypassed(https), "Direct route not preserved");
            });
            int guardFlag = Array.IndexOf(args, "--guard-work");
            if (guardFlag >= 0)
            {
                string target = Path.GetFullPath(args[guardFlag + 1]);
                Directory.CreateDirectory(target);
                foreach (string behavior in new[] { "normal-release", "owner-EOF", "external-replacement", "guard-killed" })
                    Check("pipe-" + behavior, () => GuardScenario(target, manual, port, behavior).GetAwaiter().GetResult());
                File.WriteAllText(Path.Combine(target, "lease-test-results.json"), JsonSerializer.Serialize(new { passed }));
            }
            if (args.Contains("--read-flags"))
            {
                var snap = new WinInetSettings().Read(); // The only native access in this executable is read-only.
                Console.WriteLine($"Actual WinINet flags {snap.Flags}, server configured={snap.Server.Length != 0}, PAC configured={snap.Pac.Length != 0}");
            }
            Console.WriteLine(JsonSerializer.Serialize(new { passed }));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex);
            return 1;
        }
    }

    static async Task GuardScenario(string root, ProxySnapshot original, int port, string behavior)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root,Guid.NewGuid().ToString("N"))).FullName;
        var data = Path.Combine(folder, "simulated-settings.json");
        var journal = Path.Combine(folder, "simulated-journal.json");
        File.WriteAllText(data, JsonSerializer.Serialize(original));
        var file = new FileSettings(data);
        var external = original with { Flags = 5, Server = "outside.example:8989", Pac = "http://new.example/proxy.pac" };
        async Task Cycle(string how)
        {
            string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            using var pipe = new NamedPipeServerStream("FlowDesk.Proxy." + token, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            var args = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var argument in new[] { "--fake-guard", token, data, journal }) args.ArgumentList.Add(argument);
            using var child = Process.Start(args)!;
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await pipe.WaitForConnectionAsync(deadline.Token);
                using var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 1024, true);
                // The pipe owns its lifetime. Re-flushing a writer after the intentional broken pipe
                // would replace the result of the recovery scenario with an ObjectDisposedException.
                var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, true) { AutoFlush = true };
                await writer.WriteLineAsync(JsonSerializer.Serialize(new SystemProxyLease.Request(original, port)));
                using var first = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
                Assert(first.RootElement.GetProperty("Ok").GetBoolean(), "Guard refused isolated request");
                Assert(File.Exists(journal) && file.Read().Server.Contains(port.ToString()), "Guard did not journal and attach");
                if (how == "guard-killed")
                {
                    child.Kill();
                    await child.WaitForExitAsync(deadline.Token);
                    Assert(File.Exists(journal), "Journal vanished when the test helper was killed");
                    return;
                }
                if (how == "external-replacement") File.WriteAllText(data, JsonSerializer.Serialize(external));
                if (how == "normal-release")
                {
                    await writer.WriteLineAsync("release");
                    using var reply = JsonDocument.Parse((await reader.ReadLineAsync(deadline.Token))!);
                    Assert(reply.RootElement.GetProperty("Ok").GetBoolean(), "Normal release was not acknowledged");
                }
                else
                {
                    writer.Dispose();
                    reader.Dispose();
                    pipe.Dispose(); // Abrupt owner EOF should trigger the same cleanup path.
                }
                await child.WaitForExitAsync(deadline.Token);
                Assert(child.ExitCode == 0, "Guard exited unsuccessfully");
            }
            finally { if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); } }
        }
        await Cycle(behavior);
        // The next guard alone must recover the previous guard's abandoned, durable journal.
        if (behavior == "guard-killed") await Cycle("normal-release");
        Assert(file.Read() == (behavior == "external-replacement" ? external : original),
            "Simulated final proxy was not byte-for-byte restored or user change not respected");
        Assert(!File.Exists(journal), "Guard left its lease journal after successful recovery");
    }
}

sealed class FakeSettings(ProxySnapshot original) : IProxySettings
{
    public ProxySnapshot Value = original;
    public int WriteCount;
    public bool FailNextWrite;
    public ProxySnapshot Read() => Value;
    public void Write(int flags, string server)
    {
        if (FailNextWrite) { FailNextWrite = false; throw new IOException("Test store temporarily unwritable"); }
        WriteCount++;
        Value = Value with { Flags = flags, Server = server };
    }
}

sealed class FileSettings(string file) : IProxySettings
{
    public ProxySnapshot Read() => JsonSerializer.Deserialize<ProxySnapshot>(File.ReadAllBytes(file))!;
    public void Write(int flags, string server)
    {
        var current = Read();
        File.WriteAllText(file, JsonSerializer.Serialize(current with { Flags = flags, Server = server }));
    }
}
