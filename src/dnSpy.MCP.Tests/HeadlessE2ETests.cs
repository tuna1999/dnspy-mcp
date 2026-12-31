using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace dnSpy.MCP.Tests;

/// <summary>
/// End-to-end tests that spawn the headless stdio MCP server as a real child
/// process — the same way Claude Desktop / Cursor launch it — and drive the
/// JSON-RPC protocol over stdin/stdout. Covers initialize handshake, tool
/// discovery, and a real decompile round-trip on the SampleLibrary fixture.
/// </summary>
public class HeadlessE2ETests {
    private const int ResponseTimeoutMs = 60_000;

    /// <summary>
    /// Child-process wrapper around the headless server, spawned the same way
    /// an MCP client (Claude Desktop / Cursor) would spawn it. The server is
    /// run with `dotnet` from its own build output directory, where its
    /// runtimeconfig.json and deps.json live (running the bare DLL from the
    /// test output directory fails — those files are not copied by
    /// ProjectReference). stderr is captured to a ring buffer for failure
    /// diagnostics and drained continuously so the pipe never blocks the child.
    /// </summary>
    private sealed class HeadlessProcess : IDisposable {
        public Process Process { get; }
        private readonly Task _stderrDrain;
        private readonly System.Text.StringBuilder _stderrTail = new();
        private readonly System.Collections.Generic.Dictionary<int, JsonNode> _early = new();

        public string StderrTail {
            get { lock (_stderrTail) return _stderrTail.ToString(); }
        }

        /// <summary>Locates the headless build output (same config as the test run).</summary>
        private static string FindHeadlessDir() {
            // <repo>/src/dnSpy.MCP.Tests/bin/<cfg>/net10.0-windows/ → 4 levels up = <repo>/src
            var srcDir = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
                "..", "..", "..", ".."));
            foreach (var cfg in new[] { "Release", "Debug" }) {
                var dir = Path.Combine(srcDir, "dnSpy.MCP.Headless", "bin", cfg, "net10.0-windows");
                if (File.Exists(Path.Combine(dir, "dnspy-mcp-headless.dll")))
                    return dir;
            }
            throw new InvalidOperationException(
                "headless build output not found under src/dnSpy.MCP.Headless/bin — build the solution first");
        }

        public HeadlessProcess(params string[] extraArgs) {
            var headlessDir = FindHeadlessDir();
            var psi = new ProcessStartInfo("dotnet") {
                WorkingDirectory = headlessDir,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("dnspy-mcp-headless.dll");
            foreach (var arg in extraArgs)
                psi.ArgumentList.Add(arg);

            Process = Process.Start(psi)
                ?? throw new InvalidOperationException("failed to spawn dotnet");
            _stderrDrain = Task.Run(async () => {
                try {
                    var buf = new char[4096];
                    while (true) {
                        var n = await Process.StandardError.ReadAsync(buf, 0, buf.Length);
                        if (n <= 0) break;
                        lock (_stderrTail) {
                            _stderrTail.Append(buf, 0, n);
                            if (_stderrTail.Length > 4000)
                                _stderrTail.Remove(0, _stderrTail.Length - 4000);
                        }
                    }
                }
                catch { /* process killed */ }
            });
        }

        /// <summary>Sends a request and returns the first response with matching id.</summary>
        public async Task<JsonNode> RequestAsync(int id, string method, string paramsJson, int timeoutMs = ResponseTimeoutMs) {
            await SendAsync(id, method, paramsJson);
            return await ReadResponseAsync(id, timeoutMs);
        }

        public Task SendAsync(int id, string method, string paramsJson) =>
            Process.StandardInput.WriteLineAsync(
                $"{{\"jsonrpc\":\"2.0\",\"id\":{id},\"method\":\"{method}\",\"params\":{paramsJson}}}");

        /// <summary>Responses to overlapping requests may arrive in any order.</summary>
        public async Task<JsonNode> ReadResponseAsync(int id, int timeoutMs = ResponseTimeoutMs) {
            if (_early.Remove(id, out var early))
                return early;
            using var cts = new CancellationTokenSource(timeoutMs);
            while (true) {
                var line = await Process.StandardOutput.ReadLineAsync().WaitAsync(cts.Token);
                line.Should().NotBeNull(
                    "server exited or timed out before responding; stderr tail:{0}",
                    Environment.NewLine + StderrTail);
                var msg = JsonNode.Parse(line!)!;
                if (msg["id"] is not { } msgId)
                    continue; // notification
                if (msgId.GetValue<int>() == id)
                    return msg;
                _early[msgId.GetValue<int>()] = msg;
            }
        }

        public Task NotifyAsync(string method) =>
            Process.StandardInput.WriteLineAsync($"{{\"jsonrpc\":\"2.0\",\"method\":\"{method}\"}}");

        public void Dispose() {
            try { Process.Kill(entireProcessTree: true); } catch { /* already exited */ }
            if (!Process.WaitForExit(5000))
                Process.Dispose();
            _stderrDrain.Wait(5000);
        }
    }

    private static Task<JsonNode> InitializeAsync(HeadlessProcess hp) =>
        hp.RequestAsync(1, "initialize",
            "{\"protocolVersion\":\"2025-06-18\",\"capabilities\":{}," +
            "\"clientInfo\":{\"name\":\"e2e-test\",\"version\":\"1.0\"}}");

    [Fact]
    public async Task Initialize_returns_server_info() {
        using var hp = new HeadlessProcess();
        var resp = await InitializeAsync(hp);
        resp["error"].Should().BeNull("initialize must not fail");
        resp["result"]!["serverInfo"]!["name"]!.GetValue<string>()
            .Should().Be("dnspy-mcp-headless");
    }

    [Fact]
    public async Task Tools_list_exposes_all_core_tools() {
        using var hp = new HeadlessProcess();
        await InitializeAsync(hp);
        await hp.NotifyAsync("notifications/initialized");

        var resp = await hp.RequestAsync(2, "tools/list", "{}");
        resp["error"].Should().BeNull();

        var names = resp["result"]!["tools"]!.AsArray()
            .Select(t => t!["name"]!.GetValue<string>())
            .ToArray();

        // Core contributes exactly 39 tools; the 2 Extension-only UI tools
        // (get_selected_node, refresh_u_i) are intentionally NOT in headless.
        names.Should().HaveCount(39);
        names.Should().NotContain("get_selected_node", "UI tool must not exist in headless");
        foreach (var expected in new[] {
            "load_assembly", "close_assembly", "close_all_assemblies", "save_assembly", "list_loaded_assemblies",
            "decompile_method", "decompile_type", "decompile_assembly",
            "search_types", "search_methods", "grep",
            "get_method_il", "get_type_hierarchy", "get_xrefs_to",
            "rename_class", "rename_method", "rename_namespace", "update_method_body", "patch_il"
        })
            names.Should().Contain(expected);
    }

    [Fact]
    public async Task Decompile_method_on_preloaded_sample_library() {
        using var hp = new HeadlessProcess("--load",
            Path.Combine(AppContext.BaseDirectory, "SampleLibrary.dll"));
        await InitializeAsync(hp);
        await hp.NotifyAsync("notifications/initialized");

        var resp = await hp.RequestAsync(2, "tools/call",
            "{\"name\":\"decompile_method\"," +
            "\"arguments\":{\"methodFullNameOrToken\":\"TestNS.TestClass::TestMethod\"}}");

        resp["error"].Should().BeNull("tools/call must not return a protocol error");
        resp["result"]!["isError"]?.GetValue<bool>().Should().NotBe(true);

        var text = string.Join("\n", resp["result"]!["content"]!.AsArray()
            .Select(c => c!["text"]?.GetValue<string>() ?? ""));
        text.Should().Contain("42", "TestMethod returns the constant 42");
    }

    [Fact]
    public async Task Snake_case_argument_keys_are_normalized_to_camelCase() {
        // MCP tool names are snake_case, so agents often send parameters in
        // snake_case too (member_full_name instead of memberFullName). The
        // argument-normalization filter must accept both spellings.
        using var hp = new HeadlessProcess("--load",
            Path.Combine(AppContext.BaseDirectory, "SampleLibrary.dll"));
        await InitializeAsync(hp);
        await hp.NotifyAsync("notifications/initialized");

        var resp = await hp.RequestAsync(2, "tools/call",
            "{\"name\":\"decompile_type\"," +
            "\"arguments\":{\"type_full_name\":\"TestNS.TestClass\"}}");

        resp["error"].Should().BeNull("snake_case key must pass schema validation");
        resp["result"]!["isError"]?.GetValue<bool>().Should().NotBe(true);
        var text = string.Join("\n", resp["result"]!["content"]!.AsArray()
            .Select(c => c!["text"]?.GetValue<string>() ?? ""));
        text.Should().Contain("TestMethod", "the type must actually decompile");
    }

    private static string ToolText(JsonNode resp) =>
        string.Join("\n", resp["result"]!["content"]!.AsArray()
            .Select(c => c!["text"]?.GetValue<string>() ?? ""));

    [Fact]
    public async Task Overlapping_decompile_calls_keep_their_indentation() {
        const string call = "{\"name\":\"decompile_type\",\"arguments\":{\"typeFullName\":\"FamilyNS.NestedRunner\"}}";
        using var hp = new HeadlessProcess("--load",
            Path.Combine(AppContext.BaseDirectory, "SampleLibrary.dll"));
        await InitializeAsync(hp);
        await hp.NotifyAsync("notifications/initialized");
        var expected = ToolText(await hp.RequestAsync(2, "tools/call", call));
        expected.Should().Contain("string Run()");

        for (var id = 100; id < 200; id++)
            await hp.SendAsync(id, "tools/call", call);
        for (var id = 100; id < 200; id++)
            ToolText(await hp.ReadResponseAsync(id)).Should().Be(expected);
    }

    /// <summary>
    /// PR #1 regression: load_assembly must register the document via TryGetOrCreate
    /// (not CreateDocument) so list/search see it, and close→load must be repeatable.
    /// Covers the exact workflow: load → list → search_types → search_strings →
    /// close → load again.
    /// </summary>
    [Fact]
    public async Task Assembly_workflow_load_list_search_close_reload() {
        var fixture = Path.Combine(AppContext.BaseDirectory, "SampleLibrary.dll");

        using var hp = new HeadlessProcess();
        await InitializeAsync(hp);
        await hp.NotifyAsync("notifications/initialized");

        // 1. load_assembly
        var load = await hp.RequestAsync(2, "tools/call",
            $"{{\"name\":\"load_assembly\",\"arguments\":{{\"path\":\"{fixture.Replace("\\", "\\\\")}\"}}}}");
        load["error"].Should().BeNull();
        ToolText(load).Should().Contain("SampleLibrary", "load_assembly must report the loaded assembly");

        // 2. list_loaded_assemblies sees it
        var list1 = await hp.RequestAsync(3, "tools/call",
            "{\"name\":\"list_loaded_assemblies\",\"arguments\":{}}");
        ToolText(list1).Should().Contain("SampleLibrary", "loaded assembly must be listed");

        // 3. search_types finds fixture types
        var types = await hp.RequestAsync(4, "tools/call",
            "{\"name\":\"search_types\",\"arguments\":{\"pattern\":\"TestClass\"}}");
        types["error"].Should().BeNull();
        ToolText(types).Should().Contain("TestNS.TestClass");

        // 4. search_strings executes against the loaded module
        var strings = await hp.RequestAsync(5, "tools/call",
            "{\"name\":\"search_strings\",\"arguments\":{}}");
        strings["error"].Should().BeNull("search_strings must not return a protocol error");

        // 5. close_assembly removes it
        var close = await hp.RequestAsync(6, "tools/call",
            "{\"name\":\"close_assembly\",\"arguments\":{\"assemblyName\":\"SampleLibrary\"}}");
        ToolText(close).Should().Contain("1", "exactly one document must be removed");
        var list2 = await hp.RequestAsync(7, "tools/call",
            "{\"name\":\"list_loaded_assemblies\",\"arguments\":{}}");
        list2["error"].Should().BeNull();

        // 6. load again — PR #1: reload after close must re-register cleanly
        var reload = await hp.RequestAsync(8, "tools/call",
            $"{{\"name\":\"load_assembly\",\"arguments\":{{\"path\":\"{fixture.Replace("\\", "\\\\")}\"}}}}");
        reload["error"].Should().BeNull();
        ToolText(reload).Should().Contain("SampleLibrary", "reload after close must succeed");
        var list3 = await hp.RequestAsync(9, "tools/call",
            "{\"name\":\"list_loaded_assemblies\",\"arguments\":{}}");
        ToolText(list3).Should().Contain("SampleLibrary", "reloaded assembly must be listed again");
    }

    /// <summary>
    /// Closing unmaps the file. When a search was still reading it, the whole server
    /// died with an access violation, which no try/catch can stop.
    /// </summary>
    [Theory]
    [InlineData("close_assembly", "{\"assemblyName\":\"Microsoft.CodeAnalysis.CSharp\"}")]
    [InlineData("close_all_assemblies", "{}")]
    public async Task Closing_during_a_search_does_not_kill_the_server(string closeTool, string closeArgs) {
        var big = Path.Combine(AppContext.BaseDirectory, "Microsoft.CodeAnalysis.CSharp.dll").Replace("\\", "\\\\");
        using var hp = new HeadlessProcess();
        await InitializeAsync(hp);
        await hp.NotifyAsync("notifications/initialized");

        for (var i = 0; i < 5; i++) {
            var id = 10 + i * 10;
            var load = await hp.RequestAsync(id, "tools/call",
                $"{{\"name\":\"load_assembly\",\"arguments\":{{\"path\":\"{big}\"}}}}");
            ToolText(load).Should().Contain("Microsoft.CodeAnalysis.CSharp");

            await hp.SendAsync(id + 1, "tools/call",
                "{\"name\":\"search_strings\",\"arguments\":{\"pattern\":\"zzzz_none\"}}");
            await Task.Delay(10 + i * 10);
            await hp.SendAsync(id + 2, "tools/call", $"{{\"name\":\"{closeTool}\",\"arguments\":{closeArgs}}}");

            var search = await hp.ReadResponseAsync(id + 1);
            search["error"].Should().BeNull();
            search["result"]!["isError"]?.GetValue<bool>().Should().NotBe(true);
            ToolText(await hp.ReadResponseAsync(id + 2)).Should().Contain("1", "one assembly was loaded");
        }
    }

    [Fact]
    public async Task Single_unknown_string_arg_maps_to_missing_required_param() {
        // Agents invent synonyms ("query" for the declared "pattern", "typeName"
        // for "typeFullName"). When the required param is missing and exactly one
        // unknown string key was sent, the normalizer maps it over instead of
        // failing validation.
        using var hp = new HeadlessProcess("--load",
            Path.Combine(AppContext.BaseDirectory, "SampleLibrary.dll"));
        await InitializeAsync(hp);
        await hp.NotifyAsync("notifications/initialized");

        var resp = await hp.RequestAsync(2, "tools/call",
            "{\"name\":\"grep\",\"arguments\":{\"query\":\"TestMethod\"}}");

        resp["error"].Should().BeNull("synonym key must be mapped to the required param");
        resp["result"]!["isError"]?.GetValue<bool>().Should().NotBe(true);
        var text = string.Join("\n", resp["result"]!["content"]!.AsArray()
            .Select(c => c!["text"]?.GetValue<string>() ?? ""));
        text.Should().Contain("TestMethod", "grep must match the TestMethod member");
    }
}
