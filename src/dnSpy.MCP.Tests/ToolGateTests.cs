using System;
using System.Threading;
using System.Threading.Tasks;
using dnSpy.MCP.Core.Mcp;
using Xunit;

namespace dnSpy.MCP.Tests;

/// <summary>
/// Both transports route every tool call through <see cref="ToolGate"/>. Tools that change or
/// unload modules must run alone; otherwise metadata corrupts, or a reader touches an unmapped
/// file and the process dies.
/// </summary>
public class ToolGateTests {
    [Theory]
    [InlineData("rename_class", ToolAccess.Exclusive)]
    [InlineData("update_method_body", ToolAccess.Exclusive)]
    [InlineData("patch_il", ToolAccess.Exclusive)]
    [InlineData("save_assembly", ToolAccess.Exclusive)]
    [InlineData("close_assembly", ToolAccess.Exclusive)]
    [InlineData("close_all_assemblies", ToolAccess.Exclusive)]
    [InlineData("debug_start", ToolAccess.Serialized)]
    [InlineData("debug_get_state", ToolAccess.Serialized)]
    [InlineData("decompile_method", ToolAccess.Shared)]
    [InlineData("search_types", ToolAccess.Shared)]
    [InlineData("load_assembly", ToolAccess.Shared)]
    public void GetAccess_classifies_tools(string toolName, ToolAccess expected) =>
        Assert.Equal(expected, ToolRegistry.GetAccess(toolName));

    [Theory]
    [InlineData("rename_class", "rename_class", false)]
    [InlineData("search_strings", "close_assembly", false)]
    [InlineData("close_assembly", "search_strings", false)]
    [InlineData("debug_wait", "rename_class", false)]
    [InlineData("debug_wait", "debug_wait", false)]
    [InlineData("decompile_method", "decompile_method", true)]
    [InlineData("debug_wait", "decompile_method", true)]
    public async Task Second_call_overlaps_first_only_when_allowed(string first, string second, bool overlaps) {
        var gate = new ToolGate();
        var finishFirst = new TaskCompletionSource();
        var firstCall = gate.RunAsync(first, async () => { await finishFirst.Task; return 1; }, default).AsTask();

        var secondCall = gate.RunAsync(second, () => new ValueTask<int>(2), default).AsTask();
        var ranDuringFirst = await Task.WhenAny(secondCall, Task.Delay(200)) == secondCall;
        finishFirst.SetResult();

        Assert.Equal(overlaps, ranDuringFirst);
        Assert.Equal(1, await firstCall.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, await secondCall.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData("rename_class")]
    [InlineData("search_types")]
    [InlineData("debug_start")]
    public async Task Gate_is_released_when_work_throws(string tool) {
        var gate = new ToolGate();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            gate.RunAsync<int>(tool, () => throw new InvalidOperationException(), default).AsTask());

        await AssertIdle(gate);
    }

    [Theory]
    [InlineData("rename_class")]
    [InlineData("debug_start")]
    public async Task Cancelled_waiter_leaves_the_gate_usable(string waiter) {
        var gate = new ToolGate();
        var blocker = waiter == "rename_class" ? ToolAccess.Shared : ToolAccess.Exclusive;
        var lease = await gate.EnterAsync(blocker, default);
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            gate.RunAsync(waiter, () => new ValueTask<int>(1), cts.Token).AsTask());
        lease.Dispose();

        await AssertIdle(gate);
    }

    private static async Task AssertIdle(ToolGate gate) {
        foreach (var access in new[] { ToolAccess.Exclusive, ToolAccess.Serialized, ToolAccess.Shared, ToolAccess.Exclusive })
            (await gate.EnterAsync(access, default).WaitAsync(TimeSpan.FromSeconds(5))).Dispose();
    }
}
