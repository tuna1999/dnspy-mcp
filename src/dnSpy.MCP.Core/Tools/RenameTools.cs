using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using dnlib.DotNet;
using dnSpy.MCP.Core.Helpers;
using dnSpy.MCP.Core.Mcp;

namespace dnSpy.MCP.Core.Tools {
    public sealed class RenameTools {
        private readonly McpContext _ctx;
        public RenameTools(McpContext ctx) => _ctx = ctx;

        private TypeDef? FindType(string assembly, string @namespace, string className) {
            var fullName = FullName(@namespace, className);
            foreach (var loaded in _ctx.AssemblyLoader.GetDocuments()) {
                if (!string.Equals(loaded.AssemblyName ?? loaded.Name, assembly, StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var type in loaded.Module.GetTypes()) {
                    if (type.FullName == fullName)
                        return type;
                }
            }
            return null;
        }

        private static string FullName(string @namespace, string className) =>
            @namespace.Length == 0 ? className : $"{@namespace}.{className}";

        [Description("Renames a namespace across matching types in an assembly. Resources named after those types (eg. WinForms forms) are copied to the new name. Use dryRun=true (default) to preview changes without modifying metadata.")]
        public string RenameNamespace(
            [Description("Assembly simple name (eg. MyAssembly)")] string assembly,
            [Description("Current namespace to replace")] string oldNamespace,
            [Description("New namespace value")] string newNamespace,
            [Description("Preview only, do not modify metadata")] bool dryRun = true) {

            if (string.IsNullOrWhiteSpace(assembly) || string.IsNullOrWhiteSpace(oldNamespace) || string.IsNullOrWhiteSpace(newNamespace))
                return "Error: assembly, oldNamespace, newNamespace are required.";

            if (_ctx.AssemblyLoader.GetDocuments().Count == 0)
                return "Error: DocumentService not available.";

            var plan = new StringBuilder();
            var changedCount = 0;
            ModuleDef? modifiedModule = null;
            var resources = "";

            foreach (var loaded in _ctx.AssemblyLoader.GetDocuments()) {
                if (!string.Equals(loaded.AssemblyName ?? loaded.Name, assembly, StringComparison.OrdinalIgnoreCase))
                    continue;

                var mod = loaded.Module;
                var types = mod.GetTypes().Where(t => string.Equals(t.Namespace, oldNamespace, StringComparison.Ordinal)).ToList();
                foreach (var type in types)
                    plan.AppendLine($"{type.FullName} => {newNamespace}.{type.Name}");

                if (!dryRun && types.Count > 0) {
                    resources += RenameTypes(mod, types, t => t.Namespace = newNamespace);
                    changedCount += types.Count;
                    modifiedModule = mod;
                }
            }

            if (plan.Length == 0)
                return $"No types found in assembly '{assembly}' with namespace '{oldNamespace}'.";

            if (dryRun)
                return $"[DRY RUN] Namespace rename plan ({assembly}):\n{plan}";

            _ctx.TreeRefresh.NotifyNamespaceRenamed(assembly, oldNamespace, newNamespace);
            var saveResult = RefreshAfterRename(modifiedModule);
            return $"Renamed namespace for {changedCount} types in assembly '{assembly}'.{resources}{saveResult}";
        }

        [Description("Renames one class (type) in an assembly+namespace. A resource named after the class (eg. a WinForms form's) is copied to the new name. Use dryRun=true (default) to preview first.")]
        public string RenameClass(
            [Description("Assembly simple name (eg. MyAssembly)")] string assembly,
            [Description("Namespace containing the class; empty string if it has none")] string @namespace,
            [Description("Current class name (without namespace); Outer/Inner for a nested class, with the outer class's namespace")] string oldClassName,
            [Description("New class name; for a nested class, only its own name (Inner)") ] string newClassName,
            [Description("Preview only, do not modify metadata")] bool dryRun = true) {

            if (string.IsNullOrWhiteSpace(assembly) || @namespace is null || string.IsNullOrWhiteSpace(oldClassName) || string.IsNullOrWhiteSpace(newClassName))
                return "Error: assembly, namespace, oldClassName, newClassName are required.";
            if (newClassName.Contains('/'))
                return "Error: newClassName must be the class's own name, without its outer class.";

            if (_ctx.AssemblyLoader.GetDocuments().Count == 0)
                return "Error: DocumentService not available.";

            var target = FindType(assembly, @namespace, oldClassName);

            if (target == null)
                return $"Class '{FullName(@namespace, oldClassName)}' not found in assembly '{assembly}'.";

            var oldFullName = target.FullName;
            var newFullName = oldFullName[..^target.Name.String.Length] + newClassName;
            if (dryRun)
                return $"[DRY RUN] Class rename plan: {oldFullName} => {newFullName}";

            var resources = RenameTypes(target.Module, new[] { target }, t => t.Name = newClassName);
            var saveResult = RefreshAfterRename(target.Module);
            return $"Renamed class: {oldFullName} => {newFullName}.{resources}{saveResult}";
        }

        [Description("Renames methods in a class by exact or partial match, together with the overrides and interface methods that must keep the same name. Refused if one of those is in another assembly. Use dryRun=true (default) to preview first.")]
        public string RenameMethod(
            [Description("Assembly simple name (eg. MyAssembly)")] string assembly,
            [Description("Namespace containing the class; empty string if it has none")] string @namespace,
            [Description("Class name (without namespace); Outer/Inner for a nested class, with the outer class's namespace")] string className,
            [Description("Method name or substring to match")] string methodName,
            [Description("New method name") ] string newName,
            [Description("If true, match methodName by substring; otherwise exact match") ] bool partialMatch = false,
            [Description("Preview only, do not modify metadata")] bool dryRun = true) {

            if (string.IsNullOrWhiteSpace(assembly) || @namespace is null || string.IsNullOrWhiteSpace(className) || string.IsNullOrWhiteSpace(methodName) || string.IsNullOrWhiteSpace(newName))
                return "Error: assembly, namespace, className, methodName, newName are required.";

            if (_ctx.AssemblyLoader.GetDocuments().Count == 0)
                return "Error: DocumentService not available.";

            var targetType = FindType(assembly, @namespace, className);

            if (targetType == null)
                return $"Class '{FullName(@namespace, className)}' not found in assembly '{assembly}'.";

            var matches = new HashSet<MethodDef>();

            foreach (var method in targetType.Methods) {
                var name = method.Name.String;
                var matched = partialMatch
                    ? name.Contains(methodName, StringComparison.Ordinal)
                    : string.Equals(name, methodName, StringComparison.Ordinal);

                if (matched)
                    matches.Add(method);
            }

            if (matches.Count == 0)
                return partialMatch
                    ? $"No methods containing '{methodName}' found in '{targetType.FullName}'."
                    : $"Method '{methodName}' not found in '{targetType.FullName}'.";

            var matchCount = matches.Count;
            if (MethodFamily.Expand(matches, targetType.Module) is { } problem)
                return $"Error: {problem} Nothing was renamed.";

            if (dryRun)
                return $"[DRY RUN] Method rename plan:\n{string.Concat(matches.Select(m => $"{m.DeclaringType.FullName}::{m.Name} => {newName}\n"))}";

            // Resolve by the old name, so before any method is renamed.
            var references = ReferencesTo(matches, targetType.Module);
            foreach (var method in matches)
                method.Name = (UTF8String)newName;
            foreach (var reference in references)
                reference.Name = (UTF8String)newName;

            var saveResult = RefreshAfterRename(targetType.Module);
            var related = matches.Count == matchCount ? "" : $" Also renamed {matches.Count - matchCount} related overrides and interface methods.";
            return $"Renamed {matchCount} methods in '{targetType.FullName}'.{related}{saveResult}";
        }

        /// <summary>
        /// Attributes store typeof(...) values and enum types by name, even for types of the same
        /// module, so those references must be found before the rename and updated after it.
        /// Returns a note about the resources that follow the types.
        /// </summary>
        private static string RenameTypes(ModuleDef module, IReadOnlyList<TypeDef> types, Action<TypeDef> rename) {
            var byName = types.ToLookup(t => t.FullName);
            var references = new List<(TypeRef Reference, TypeDef Type)>();

            foreach (var attribute in new MemberFinder().FindAll(module).CustomAttributes.Keys) {
                foreach (var argument in attribute.ConstructorArguments)
                    AddArgument(argument);
                foreach (var named in attribute.NamedArguments) {
                    AddType(named.Type);
                    AddArgument(named.Argument);
                }
            }

            var resources = types.Concat(types.SelectMany(t => t.GetTypes()))
                .Select(t => (Type: t, Resource: module.Resources.FindEmbeddedResource(ResourceName(t))))
                .Where(r => r.Resource != null).ToList();

            foreach (var type in types)
                rename(type);
            foreach (var (reference, type) in references) {
                reference.Namespace = type.Namespace;
                reference.Name = type.Name;
            }
            return CopyResources(module, resources);

            void AddArgument(CAArgument argument) {
                AddType(argument.Type);
                switch (argument.Value) {
                case TypeSig type: AddType(type); break;
                case CAArgument boxed: AddArgument(boxed); break;
                case IList<CAArgument> items:
                    foreach (var item in items)
                        AddArgument(item);
                    break;
                }
            }

            void AddType(TypeSig? sig) {
                for (; sig != null; sig = sig.Next) {
                    if (sig is GenericInstSig generic) {
                        AddType(generic.GenericType);
                        foreach (var argument in generic.GenericArguments)
                            AddType(argument);
                    }
                    // A nested type's reference points to a reference to its outer type.
                    for (var r = (sig as TypeDefOrRefSig)?.TypeRef; r != null; r = r.ResolutionScope as TypeRef) {
                        if (r.DefinitionAssembly?.Name == module.Assembly?.Name && byName[r.FullName].FirstOrDefault() is { } type)
                            references.Add((r, type));
                    }
                }
            }
        }

        /// <summary>The name ResourceManager(Type) looks for; it leaves out the outer classes.</summary>
        private static string ResourceName(TypeDef type) {
            var outermost = type;
            while (outermost.DeclaringType is { } outer)
                outermost = outer;
            return FullName(outermost.Namespace, type.Name) + ".resources";
        }

        /// <summary>
        /// Copies instead of renaming: generated Resources classes and nested classes with the same
        /// name can still ask for the old name, through a string that may be encrypted.
        /// </summary>
        private static string CopyResources(ModuleDef module, List<(TypeDef Type, EmbeddedResource Resource)> resources) {
            var note = new StringBuilder();
            foreach (var (type, resource) in resources) {
                var name = ResourceName(type);
                if (name == resource.Name)
                    continue;
                var data = resource.CreateReader().ToArray();
                if (module.Resources.Find(name) is not { } existing) {
                    module.Resources.Add(new EmbeddedResource(name, data, resource.Attributes));
                    note.Append($" Copied resource {resource.Name} => {name}.");
                }
                else if (existing is not EmbeddedResource embedded || !embedded.CreateReader().ToArray().AsSpan().SequenceEqual(data))
                    note.Append($" Warning: a different resource named {name} already exists, so {type.FullName} will load that one instead of {resource.Name}.");
            }
            return note.ToString();
        }

        /// <summary>
        /// Methods of generic types are called through references that hold the name, even from
        /// inside the same module. The walk covers method bodies because dnlib creates a separate
        /// reference object for each generic context.
        /// </summary>
        private static List<MemberRef> ReferencesTo(HashSet<MethodDef> methods, ModuleDef module) {
            var names = methods.Select(m => m.Name).ToHashSet();
            return new MemberFinder().FindAll(module).MemberRefs.Keys
                .Where(r => r.IsMethodRef && names.Contains(r.Name)
                    && r.DeclaringType?.ScopeType is TypeDef
                    && r.ResolveMethod() is { } method && methods.Contains(method))
                .ToList();
        }

        private string RefreshAfterRename(ModuleDef? module) {
            if (module == null)
                return "";

            _ctx.TreeRefresh.RefreshAll();

            return " (changes applied in-memory. Use save_assembly, or dnSpy's File > Save Module, to persist to disk.)";
        }
    }
}
