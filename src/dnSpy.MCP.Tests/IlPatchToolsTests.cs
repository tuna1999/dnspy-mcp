using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using dnSpy.MCP.Core.Abstractions;
using dnSpy.MCP.Core.Mcp;
using dnSpy.MCP.Core.Tools;
using dnSpy.MCP.Headless.Adapters;
using FluentAssertions;
using Xunit;

namespace dnSpy.MCP.Tests;

/// <summary>Patches a real assembly, saves it with save_assembly and runs the saved code.</summary>
public sealed class IlPatchToolsTests : IDisposable {
    private readonly string _dir = Directory.CreateTempSubdirectory("dnspy-mcp-patch").FullName;
    private readonly DnlibAssemblyLoader _loader = new();
    private readonly IlPatchTools _patch;
    private readonly AnalysisTools _analysis;
    private readonly AssemblyTools _assemblies;
    private readonly RenameTools _rename;

    public IlPatchToolsTests() {
        var ctx = new McpContext(_loader, new NoDecompiler(),
            new InlineUIThreadScheduler(), new StderrLogSink(), new NoOpTreeRefreshNotifier());
        _patch = new IlPatchTools(ctx);
        _analysis = new AnalysisTools(ctx);
        _assemblies = new AssemblyTools(ctx);
        _rename = new RenameTools(ctx);
    }

    /// <summary>The decompiler DLLs are not in the test output, and patching does not use them.</summary>
    private sealed class NoDecompiler : ISourceDecompiler {
        public string DecompileMethod(MethodDef method) => throw new NotSupportedException();
        public string DecompileType(TypeDef type) => throw new NotSupportedException();
        public string DecompileField(FieldDef field) => throw new NotSupportedException();
        public string DecompileProperty(PropertyDef property) => throw new NotSupportedException();
        public string DecompileEvent(EventDef ev) => throw new NotSupportedException();
        public string DecompileModule(ModuleDef module) => throw new NotSupportedException();
    }

    public void Dispose() {
        _loader.CloseAll();
        Directory.Delete(_dir, recursive: true);
    }

    private static string Sample => Path.Combine(AppContext.BaseDirectory, "SampleLibrary.dll");

    private ModuleDef Load(string path) {
        var result = _loader.Load(path);
        result.Success.Should().BeTrue(result.Error);
        return result.Module!.Module;
    }

    private void Patch(string method, string body) =>
        _patch.UpdateMethodBody(method, body, dryRun: false).Should().StartWith("Patched method body");

    private Assembly SaveAndRun() {
        var path = Path.Combine(_dir, "saved.dll");
        _assemblies.SaveAssembly("SampleLibrary", path).Should().StartWith("Saved");
        return new AssemblyLoadContext("patched").LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
    }

    private static object? Call(Type type, string method, object? instance, params object?[] args) =>
        type.GetMethod(method, BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)!.Invoke(instance, args);

    /// <summary>IL_XXXX labels of a method, as an agent reads them from get_method_il.</summary>
    private List<(string Label, string Text)> Listing(string method) =>
        Regex.Matches(_analysis.GetMethodIl(method), @"^\s*(IL_[0-9A-F]{4}): (.*?)\s*$", RegexOptions.Multiline)
            .Select(m => (m.Groups[1].Value, m.Groups[2].Value)).ToList();

    [Fact]
    public void CSharp_patches_run_after_saving() {
        Load(Sample);
        Patch("PatchNS.Plain::Secret", "@this._secret += 2; return @this._secret;");
        Patch("PatchNS.Plain::Answer",
            "Console.Write(\"\"); return System.Linq.Enumerable.Sum(new System.Collections.Generic.List<int> { 40, 2 });");
        Patch("PatchNS.Point::Bump", "@this.X += grid[0][1, 0]; return @this.X;");

        var saved = SaveAndRun();
        var plain = saved.GetType("PatchNS.Plain")!;
        Call(plain, "Secret", Activator.CreateInstance(plain)).Should().Be(7);
        Call(plain, "Answer", null).Should().Be(42);
        var point = saved.GetType("PatchNS.Point")!;
        Call(point, "Bump", Activator.CreateInstance(point), (object)new[] { new[,] { { 0 }, { 9 } } }).Should().Be(9);

        saved.GetReferencedAssemblies().Select(a => a.Name)
            .Should().NotContain("System.Private.CoreLib", "that is an implementation detail of this process's runtime");
    }

    /// <summary>
    /// The compiler sees where a type really lives (System.Private.CoreLib of this process).
    /// Writing that into the target ties it to one runtime version and breaks it elsewhere.
    /// </summary>
    [Theory]
    [InlineData("System.Threading.Thread.Sleep(0); return 4;")]
    [InlineData("return System.Runtime.InteropServices.Marshal.SizeOf<int>();")]
    [InlineData("return new System.Span<int>(new int[4]).Length;")]
    [InlineData("var n = 3; return System.Threading.Interlocked.Increment(ref n);")]
    public void CSharp_patches_never_reference_the_private_core_library(string body) {
        Load(Sample);
        Patch("PatchNS.Plain::Answer", body);

        var saved = SaveAndRun();
        Call(saved.GetType("PatchNS.Plain")!, "Answer", null).Should().Be(4);
        saved.GetReferencedAssemblies().Select(a => a.Name).Should().NotContain("System.Private.CoreLib");
    }

    [Fact]
    public void CSharp_patches_are_refused_when_only_the_private_core_library_has_the_type() {
        Load(Sample);
        _patch.UpdateMethodBody("PatchNS.Plain::Answer", "return System.Runtime.Intrinsics.Vector128<int>.Count;", dryRun: false)
            .Should().Contain("can only be reached through System.Private.CoreLib");
    }

    [Fact]
    public void CSharp_patches_handle_generic_types_methods_and_byref_parameters() {
        Load(Sample);
        Patch("PatchNS.Box`1::Swap",
            "text = typeof(U).Name + others.Length; count += others.Length; var old = @this._item; @this._item = default; return old;");
        Patch("PatchNS.Box`1/Inner`1::Pair",
            "return new System.Collections.Generic.KeyValuePair<T, V>(key, value);");

        var box = SaveAndRun().GetType("PatchNS.Box`1")!;
        var ofString = box.MakeGenericType(typeof(string));
        var args = new object?[] { new[] { 1, 2, 3 }, 10, null };
        var swap = ofString.GetMethod("Swap")!.MakeGenericMethod(typeof(int));
        swap.Invoke(Activator.CreateInstance(ofString, "kept"), args).Should().Be("kept");
        args[1].Should().Be(13);
        args[2].Should().Be("Int323");

        var inner = box.GetNestedType("Inner`1")!.MakeGenericType(typeof(string), typeof(int));
        Call(inner, "Pair", Activator.CreateInstance(inner), "k", 4).Should().Be(new KeyValuePair<string, int>("k", 4));
    }

    [Fact]
    public void Names_mangled_by_an_obfuscator_are_reachable_by_token() {
        var obfuscated = Path.Combine(_dir, "obfuscated.dll");
        using (var original = ModuleDefMD.Load(Sample)) {
            var victim = original.Find("PatchNS.Plain", false);
            victim.FindField("_secret").Name = "\u0002";
            victim.FindMethod("Secret").Name = "???";
            victim.FindMethod("Length").Name = "???";
            victim.Name = "\u0001";
            victim.Namespace = "";
            original.Write(obfuscated);
        }

        var type = Load(obfuscated).Types.Single(t => t.Name == "\u0001");
        var secret = type.Methods.Single(m => m.Name == "???" && !m.IsStatic);
        var length = type.Methods.Single(m => m.Name == "???" && m.IsStatic);
        Patch($"0x{secret.MDToken.Raw:X8}",
            $"T_{type.MDToken.Raw:X8} self = @this; return self.F_{type.Fields[0].MDToken.Raw:X8} * T_{type.MDToken.Raw:X8}.M_{length.MDToken.Raw:X8}(\"abc\");");

        var saved = SaveAndRun().GetTypes().Single(t => t.Name == "\u0001");
        saved.GetMethods().Single(m => m.Name == "???" && !m.IsStatic)
            .Invoke(Activator.CreateInstance(saved), null).Should().Be(15);
    }

    [Fact]
    public void Members_used_by_a_patch_can_be_renamed_afterwards() {
        var plain = Load(Sample).Find("PatchNS.Plain", false);
        Patch("PatchNS.Plain::Secret", "return @this._secret;");
        Patch("PatchNS.Plain::Answer",
            "return PatchNS.Plain.Same<int>(PatchNS.Plain.Length(\"abc\")) + new PatchNS.Plain().Secret();");

        plain.FindField("_secret").Name = "renamed";
        foreach (var name in new[] { "Same", "Length", "Secret" })
            _rename.RenameMethod("SampleLibrary", "PatchNS", "Plain", name, name + "2", dryRun: false)
                .Should().StartWith("Renamed 1 methods");

        Call(SaveAndRun().GetType("PatchNS.Plain")!, "Answer", null).Should().Be(8);
    }

    [Fact]
    public void Methods_of_generic_types_can_be_renamed() {
        Load(Sample);
        Patch("PatchNS.Plain::Length", "return new PatchNS.Box<string>(s).Peek().Length;");

        foreach (var name in new[] { "Peek", "PeekAgain" })
            _rename.RenameMethod("SampleLibrary", "PatchNS", "Box`1", name, name + "2", dryRun: false)
                .Should().StartWith("Renamed 1 methods");

        var plain = SaveAndRun().GetType("PatchNS.Plain")!;
        Call(plain, "Unbox", null, "ab").Should().Be("abab");
        Call(plain, "Length", null, "abc").Should().Be(3);
    }

    [Fact]
    public void Patches_that_cannot_work_leave_the_method_alone() {
        var method = Load(Sample).Find("PatchNS.Plain", false).FindMethod("Answer");
        var before = method.Body;

        _patch.UpdateMethodBody("PatchNS.Plain::Answer", "return nope;", dryRun: false).Should().Contain("CS0103 (line 1)");
        _patch.UpdateMethodBody("PatchNS.Plain::Answer", "Func<int> f = () => 3; return f();", dryRun: false)
            .Should().Contain("helper types");
        _patch.UpdateMethodBody("PatchNS.Plain::Answer", "return 3;").Should().StartWith("[DRY RUN]");

        method.Body.Should().BeSameAs(before);
    }

    [Fact]
    public void Patch_il_edits_run_after_saving() {
        Load(Sample);
        var answer = Listing("PatchNS.Plain::Answer");
        var one = answer.FindIndex(i => i.Text == "ldc.i4.1");
        _patch.PatchIl("PatchNS.Plain::Answer", string.Join("\n",
            $"insert {answer[one].Label} ldstr \"a\\\"b\"",
            $"insert {answer[one].Label} call System.Int32 PatchNS.Plain::Length(System.String)",
            $"replace {answer[one].Label} ldc.i4.s 39",
            $"insert {answer[one + 1].Label} add"), dryRun: false).Should().StartWith("Patched IL");

        // A body with an exception handler, whose bounds must survive the copy.
        var minusOne = Listing("PatchNS.Plain::Parse").Single(i => i.Text == "ldc.i4.m1").Label;
        _patch.PatchIl("PatchNS.Plain::Parse", $"replace {minusOne} ldc.i4 -0x7", dryRun: false).Should().StartWith("Patched IL");

        var plain = SaveAndRun().GetType("PatchNS.Plain")!;
        Call(plain, "Answer", null).Should().Be(42);
        Call(plain, "Parse", null, "12").Should().Be(12);
        Call(plain, "Parse", null, "x").Should().Be(-7);
    }

    [Fact]
    public void Patch_il_refuses_edits_that_break_the_method() {
        var method = Load(Sample).Find("PatchNS.Plain", false).FindMethod("Answer");
        var before = method.Body;
        var one = Listing("PatchNS.Plain::Answer").Single(i => i.Text == "ldc.i4.1").Label;

        string Try(string edits) => _patch.PatchIl("PatchNS.Plain::Answer", edits, dryRun: false);
        Try($"nop {one}").Should().Contain("would break").And.Contain("needs 1 value(s) on the stack");
        Try($"insert {one} ldc.i4.0").Should().Contain("would break");
        Try($"replace {one} br IL_0FFF").Should().Contain("no instruction starts at IL_0FFF");
        Try($"replace {one} call 0x04000001").Should().Contain("not a method");
        Try($"replace {one} ldc.i4 99999999999").Should().Contain("Error in edit 1");

        method.Body.Should().BeSameAs(before);
        before.Instructions.Should().Contain(i => i.OpCode.Name == "ldc.i4.1");
    }

    /// <summary>Obfuscated code looks up methods and strings by number, which nothing updates on save.</summary>
    [Fact]
    public void Saving_keeps_metadata_tokens_and_string_offsets() {
        Load(Sample);
        Patch("PatchNS.Plain::Answer", "Console.Write(\"brand new\"); return System.Linq.Enumerable.Sum(new[] { 40, 2 });");
        var saved = SaveAndRun();
        Call(saved.GetType("PatchNS.Plain")!, "Answer", null).Should().Be(42);

        using var original = ModuleDefMD.Load(Sample);
        var methods = original.GetTypes().SelectMany(t => t.Methods).ToList();
        methods.Should().NotBeEmpty();
        foreach (var method in methods) {
            var found = saved.ManifestModule.ResolveMethod(method.MDToken.ToInt32())!;
            $"{found.DeclaringType!.MetadataToken:X8} {found.Name}".Should().Be($"{method.DeclaringType.MDToken.Raw:X8} {method.Name}");
        }

        using var pe = new PEReader(File.OpenRead(Sample));
        var metadata = pe.GetMetadataReader();
        var strings = 0;
        for (var handle = metadata.GetNextHandle(MetadataTokens.UserStringHandle(0)); !handle.IsNil; handle = metadata.GetNextHandle(handle)) {
            var text = metadata.GetUserString(handle);
            if (text.Length == 0) continue; // heap padding
            saved.ManifestModule.ResolveString(0x70000000 | MetadataTokens.GetHeapOffset(handle)).Should().Be(text);
            strings++;
        }
        strings.Should().BePositive();
    }

    /// <summary>.NET runs the precompiled code in these files, so a patch only works if saving drops it.</summary>
    [Fact]
    public void Patches_to_ReadyToRun_assemblies_run_after_saving() {
        // The runtime's own libraries are ReadyToRun.
        var source = typeof(System.Web.HttpUtility).Assembly.Location;
        using (var pe = new PEReader(File.OpenRead(source)))
            pe.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory.Size.Should().BePositive("the test needs a ReadyToRun file");
        Load(source);
        Patch("System.Web.HttpUtility::UrlPathEncode", "return \"patched\";");

        var path = Path.Combine(_dir, "r2r.dll");
        _assemblies.SaveAssembly("System.Web.HttpUtility", path).Should().StartWith("Saved").And.Contain("ReadyToRun");

        using (var pe = new PEReader(File.OpenRead(path))) {
            pe.PEHeaders.CorHeader!.ManagedNativeHeaderDirectory.Size.Should().Be(0);
            pe.PEHeaders.CorHeader.Flags.Should().HaveFlag(CorFlags.ILOnly).And.NotHaveFlag(CorFlags.ILLibrary);
            pe.PEHeaders.CoffHeader.Machine.Should().Be(System.Reflection.PortableExecutable.Machine.I386, "it was AnyCPU before precompiling");
            pe.PEHeaders.PEHeader!.Magic.Should().Be(PEMagic.PE32);
        }
        var saved = new AssemblyLoadContext("r2r").LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
        Call(saved.GetType("System.Web.HttpUtility")!, "UrlPathEncode", null, "a b").Should().Be("patched");
    }

    [Fact]
    public void Classes_without_a_namespace_can_be_renamed() {
        var module = Load(Sample);
        var plain = module.Find("PatchNS.Plain", false);
        plain.Namespace = "";
        // Nested types have no namespace either, and this one is found first.
        var nested = new TypeDefUser("", "Plain");
        module.Types[0].NestedTypes.Add(nested);

        _rename.RenameMethod("SampleLibrary", "", "Plain", "Secret", "Renamed", dryRun: false).Should().StartWith("Renamed 1 methods");
        plain.FindMethod("Renamed").Should().NotBeNull();

        _rename.RenameClass("SampleLibrary", "", "Plain", "Fancy").Should().Be("[DRY RUN] Class rename plan: Plain => Fancy");
        _rename.RenameClass("SampleLibrary", "", "Plain", "Fancy", dryRun: false).Should().StartWith("Renamed class: Plain => Fancy.");
        plain.Name.String.Should().Be("Fancy");
        nested.Name.String.Should().Be("Plain");

        _rename.RenameClass("SampleLibrary", "", "Missing", "X").Should().StartWith("Class 'Missing' not found");
    }

    [Fact]
    public void Save_assembly_never_overwrites() {
        Load(Sample);
        var path = Path.Combine(_dir, "taken.dll");
        File.WriteAllText(path, "keep me");
        _assemblies.SaveAssembly("SampleLibrary", path).Should().StartWith("Error");
        File.ReadAllText(path).Should().Be("keep me");
    }
}
