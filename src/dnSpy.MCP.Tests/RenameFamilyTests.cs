using System;
using System.IO;
using System.Linq;
using System.Runtime.Loader;
using dnlib.DotNet;
using dnSpy.MCP.Core.Abstractions;
using dnSpy.MCP.Core.Mcp;
using dnSpy.MCP.Core.Tools;
using dnSpy.MCP.Headless.Adapters;
using FluentAssertions;
using Xunit;

namespace dnSpy.MCP.Tests;

/// <summary>Renames methods tied to others by overrides and interfaces, then runs the saved code.</summary>
public sealed class RenameFamilyTests : IDisposable {
    private const string Expected =
        "implicit implicit explicit explicit-generic own int string base mid leaf unrelated holder outside extra 7 dim";

    private const string NestedExpected = "node sub deep crate True True True";
    private readonly string _dir = Directory.CreateTempSubdirectory("dnspy-mcp-rename").FullName;
    private readonly DnlibAssemblyLoader _loader = new();
    private readonly RenameTools _rename;
    private readonly AssemblyTools _assemblies;
    private readonly ModuleDef _module;

    public RenameFamilyTests() {
        var ctx = new McpContext(_loader, new NoDecompiler(),
            new InlineUIThreadScheduler(), new StderrLogSink(), new NoOpTreeRefreshNotifier());
        _rename = new RenameTools(ctx);
        _assemblies = new AssemblyTools(ctx);
        _module = _loader.Load(Path.Combine(AppContext.BaseDirectory, "SampleLibrary.dll")).Module!.Module;
    }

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

    private string Rename(string type, string method, bool dryRun = false) =>
        _rename.RenameMethod("SampleLibrary", "FamilyNS", type, method, "Renamed", dryRun: dryRun);

    private string[] TypesWith(string method) => _module.GetTypes()
        .Where(t => t.Namespace == "FamilyNS" && t.Methods.Any(m => m.Name == method))
        .Select(t => t.Name.String).Order(StringComparer.Ordinal).ToArray();

    [Theory]
    [InlineData("IPlain", "Do", "IPlain Implicit")]
    [InlineData("Implicit", "Do", "IPlain Implicit")]
    [InlineData("Explicit", "Do", "Explicit")]
    [InlineData("IGeneric`1", "Do", "IGeneric`1 Mixed")]
    [InlineData("Mixed", "Do", "IGeneric`1 Mixed")]
    [InlineData("Base`2", "Vm", "Base`2 Leaf Mid`2")]
    [InlineData("Mid`2", "Vm", "Base`2 Leaf Mid`2")]
    [InlineData("Leaf", "Vm", "Base`2 Leaf Mid`2")]
    [InlineData("IHidden", "Hid", "Holder IHidden")]
    [InlineData("Holder", "Hid", "Holder IHidden")]
    [InlineData("Outside", "System.IComparable.CompareTo", "Outside")]
    [InlineData("Outside", "Extra", "Outside")]
    [InlineData("IBaseDim", "Dim", "IBaseDim")]
    [InlineData("IDim", "FamilyNS.IBaseDim.Dim", "IDim")]
    public void Related_methods_are_renamed_together_and_the_saved_code_runs(string type, string method, string renamed) {
        Rename(type, method).Should().StartWith("Renamed");
        TypesWith("Renamed").Should().Equal(renamed.Split(' '));
        SaveAndRun("Runner").Should().Be(Expected);
    }

    private object? SaveAndRun(string runner, string @namespace = "FamilyNS") {
        var path = Path.Combine(_dir, "saved.dll");
        _assemblies.SaveAssembly("SampleLibrary", path).Should().StartWith("Saved");
        var saved = new AssemblyLoadContext("renamed").LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
        return saved.GetType($"{@namespace}.{runner}")!.GetMethod("Run")!.Invoke(null, null);
    }

    [Theory]
    [InlineData("Shell`1/INode", "In", "Shell`1/INode Shell`1/Node Shell`1/Sub")]
    [InlineData("Shell`1/Sub", "In", "Shell`1/INode Shell`1/Node Shell`1/Sub")]
    [InlineData("Shell`1/Sub/Deep", "Go", "Shell`1/Sub/Deep")]
    [InlineData("Crate/Node", "In", "Crate/Node")]
    public void Methods_of_nested_classes_can_be_renamed(string type, string method, string renamed) {
        Rename(type, method).Should().StartWith("Renamed");
        _module.GetTypes().Where(t => t.Methods.Any(m => m.Name == "Renamed")).Select(t => t.FullName)
            .Should().BeEquivalentTo(renamed.Split(' ').Select(t => $"FamilyNS.{t}"));
        SaveAndRun("NestedRunner").Should().Be(NestedExpected);
    }

    [Theory]
    [InlineData("Shell`1/Node", "Shell`1/Renamed")]
    [InlineData("Shell`1/Sub/Deep", "Shell`1/Sub/Renamed")]
    [InlineData("Crate/Node", "Crate/Renamed")]
    [InlineData("Crate/Color", "Crate/Renamed")]
    [InlineData("Crate", "Renamed")]
    public void Nested_classes_can_be_renamed_and_the_saved_code_runs(string type, string renamed) {
        _rename.RenameClass("SampleLibrary", "FamilyNS", type, "Renamed")
            .Should().Be($"[DRY RUN] Class rename plan: FamilyNS.{type} => FamilyNS.{renamed}");
        _rename.RenameClass("SampleLibrary", "FamilyNS", type, "Renamed", dryRun: false)
            .Should().StartWith($"Renamed class: FamilyNS.{type} => FamilyNS.{renamed}.");
        _module.GetTypes().Where(t => t.Name == "Renamed").Select(t => t.FullName).Should().Equal($"FamilyNS.{renamed}");
        // Attributes must follow a second rename too.
        _rename.RenameClass("SampleLibrary", "FamilyNS", renamed, "Again", dryRun: false).Should().StartWith("Renamed class");
        SaveAndRun("NestedRunner").Should().Be(NestedExpected);
    }

    [Fact]
    public void Attributes_follow_a_renamed_namespace() {
        _rename.RenameNamespace("SampleLibrary", "FamilyNS", "Moved.NS", dryRun: false).Should().StartWith("Renamed namespace");
        _module.GetTypes().Should().NotContain(t => t.Namespace == "FamilyNS");
        SaveAndRun("NestedRunner", "Moved.NS").Should().Be(NestedExpected);
    }

    [Theory]
    [InlineData("Panel", "Renamed", "FormNS.Renamed.resources")]
    [InlineData("Panel/Dialog", "Renamed", "FormNS.Renamed.resources")]
    [InlineData("Strings", "Renamed", "FormNS.Renamed.resources")]
    public void Resources_follow_a_renamed_class(string type, string newName, string resource) {
        var before = _module.Resources.Count;
        _rename.RenameClass("SampleLibrary", "FormNS", type, newName);
        _module.Resources.Should().HaveCount(before, "a dry run changes nothing");

        _rename.RenameClass("SampleLibrary", "FormNS", type, newName, dryRun: false).Should().Contain(resource);
        _module.Resources.Should().HaveCount(before + 1);
        SaveAndRun("FormRunner", "FormNS").Should().Be("text text text");
    }

    [Fact]
    public void Resources_follow_a_renamed_namespace_and_a_second_rename() {
        _rename.RenameNamespace("SampleLibrary", "FormNS", "Moved.NS", dryRun: false).Should().StartWith("Renamed namespace");
        _rename.RenameClass("SampleLibrary", "Moved.NS", "Panel", "Again", dryRun: false).Should().StartWith("Renamed class");
        SaveAndRun("FormRunner", "Moved.NS").Should().Be("text text text");

        // Renaming back finds the original resource, so nothing is added twice.
        _rename.RenameClass("SampleLibrary", "Moved.NS", "Again", "Panel", dryRun: false).Should().StartWith("Renamed class");
        _module.Resources.Select(r => r.Name.String).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Warns_when_the_new_name_already_has_a_different_resource() {
        _module.Resources.Add(new EmbeddedResource("FormNS.Taken.resources", new byte[] { 1 }));
        _rename.RenameClass("SampleLibrary", "FormNS", "Panel", "Taken", dryRun: false)
            .Should().StartWith("Renamed class").And.Contain("Warning").And.Contain("FormNS.Taken.resources");
        _module.Resources.FindEmbeddedResource("FormNS.Taken.resources").Length.Should().Be(1);
    }

    [Fact]
    public void Nested_classes_need_their_outer_class_and_a_simple_new_name() {
        _rename.RenameClass("SampleLibrary", "FamilyNS", "Node", "X").Should().StartWith("Class 'FamilyNS.Node' not found");
        _rename.RenameClass("SampleLibrary", "FamilyNS", "Crate/Node", "Crate/X", dryRun: false).Should().StartWith("Error");
        _module.Find("FamilyNS.Crate/Node", false).Should().NotBeNull();
    }

    [Fact]
    public void Unrelated_overload_of_an_override_keeps_its_name() {
        Rename("Base`2", "Vm");
        _module.Find("FamilyNS.Leaf", false).Methods.Where(m => m.Name == "Vm")
            .Should().ContainSingle().Which.IsNewSlot.Should().BeTrue();
    }

    [Fact]
    public void Dry_run_lists_the_related_methods() {
        Rename("Leaf", "Vm", dryRun: true).Should().StartWith("[DRY RUN]")
            .And.Contain("FamilyNS.Base`2::Vm => Renamed").And.Contain("FamilyNS.Mid`2::Vm => Renamed");
        TypesWith("Renamed").Should().BeEmpty();
    }

    [Theory]
    [InlineData("Dispose", false, "System.IDisposable")]
    [InlineData("Dispose", true, "System.IDisposable::Dispose()")]
    [InlineData("ToString", false, "System.Object")]
    [InlineData("ToString", true, "System.Object::ToString()")]
    public void Refuses_when_the_other_side_is_in_another_assembly(string method, bool otherAssemblyIsOpen, string other) {
        if (otherAssemblyIsOpen) {
            var framework = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
            foreach (var name in new[] { "System.Runtime.dll", "System.Private.CoreLib.dll" })
                _loader.Load(Path.Combine(framework, name)).Success.Should().BeTrue();
        }

        Rename("Outside", method).Should().StartWith("Error").And.Contain($"{other} in another assembly");
        TypesWith(method).Should().Equal("Outside");
    }

    [Fact]
    public void Refuses_when_a_base_type_cannot_be_found() {
        _module.Find("FamilyNS.Leaf", false).BaseType =
            new TypeRefUser(_module, "Gone", "Missing", new AssemblyRefUser("Gone"));

        Rename("Leaf", "Vm").Should().StartWith("Error").And.Contain("Gone.Missing");
        TypesWith("Renamed").Should().BeEmpty();
    }
}
