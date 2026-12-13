using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using DeadCellsMultiplayerMod.GameControl;
using DeadCellsMultiplayerMod.Tools;
using Xunit;

namespace DeadCellsMultiplayerMod.ProtocolReplay.Tests;

// Opt-in. The GameControl directory is intentionally local. Run in its own test process.
public sealed class ControlApiIntegrationTests
{
    [Fact]
    public async Task LoopbackAndFileRequestsUseTheSameGameCommand()
    {
        Assert.True(TestHarness.Enabled, "Set DCCM_TEST_HARNESS=1 on the test process.");
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        Environment.SetEnvironmentVariable("DCCM_CONTROL_API", "1");
        Environment.SetEnvironmentVariable("DCCM_CONTROL_API_BIND_ANY", "0");
        Environment.SetEnvironmentVariable("DCCM_CONTROL_API_PORT", port.ToString());
        // Pump the same submitted action without initializing DCCM's native settings or Steam.
        var queue = new System.Collections.Concurrent.ConcurrentQueue<Action>();
        ControlApiServer.StartWithQueue(queue.Enqueue);
        try
        {
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false })
            {
                BaseAddress = new Uri($"http://127.0.0.1:{port}/api/"),
                Timeout = TimeSpan.FromSeconds(6)
            };
            using var get = await http.GetAsync("test/run");
            Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
            var request = new { id = "test", pid = Environment.ProcessId, command = "ping" };
            var send = http.PostAsJsonAsync("test/run", request);
            while (!send.IsCompleted)
            {
                while (queue.TryDequeue(out var next)) next();
                await Task.Delay(10);
            }
            using var reply = await send;
            reply.EnsureSuccessStatusCode();
            var body = await reply.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<JsonElement>(body);
            Assert.True(result.GetProperty("ok").GetBoolean(), body);
            Assert.Equal(Environment.ProcessId, result.GetProperty("data").GetProperty("pid").GetInt32());
            var dir = Directory.CreateTempSubdirectory("dcmm-probe-");
            var path = Path.Combine(dir.FullName, "test.cmd");
            var output = Path.Combine(dir.FullName, "test.out");
            try
            {
                File.WriteAllText(path, JsonSerializer.Serialize(request));
                TestHarness.ProcessFile(path, output);
                Assert.Equal(body, File.ReadAllText(output));
            }
            finally
            {
                File.Delete(path);
                File.Delete(output);
                dir.Delete();
            }
        }
        finally { ControlApiServer.Stop(); }
    }
}
