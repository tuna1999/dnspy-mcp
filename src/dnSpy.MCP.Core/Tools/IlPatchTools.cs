using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using dnlib.DotNet;
using dnlib.DotNet.Emit;
using dnSpy.MCP.Core.Helpers;
using dnSpy.MCP.Core.Mcp;

namespace dnSpy.MCP.Core.Tools {
    public sealed class IlPatchTools {
        private readonly McpContext _ctx;
        public IlPatchTools(McpContext ctx) => _ctx = ctx;

        [Description("Patch method body using C# statements. By default dryRun=true. Pass assemblyName when multiple binaries are loaded to avoid patching the wrong one. Use @this for the instance; private members are accessible. Names that are not valid C# are written by token: T_02000005, M_0600000A, F_04000003. Lambdas, async and iterators are not supported. Example methodBody: Console.WriteLine(\"patched\"); return 1;")]
        public string UpdateMethodBody(
            [Description("Method identifier: full name, token, or partial name")] string methodFullNameOrToken,
            [Description("C# statements for method body only")] string methodBody,
            [Description("If true, only validates and previews without modifying IL")] bool dryRun = true,
            [Description("Optional assembly simple name to scope resolution when multiple binaries are loaded")] string? assemblyName = null) {

            if (string.IsNullOrWhiteSpace(methodBody))
                return "Error: methodBody is required.";
            if (FindMethod(methodFullNameOrToken, assemblyName, out var method) is string notFound)
                return notFound;

            CilBody body;
            try {
                body = PatchCompiler.Compile(method, methodBody, ToolCallScope.Token);
            }
            catch (PatchCompileException ex) {
                return ex.Message;
            }
            catch (Exception ex) when (ex is not OperationCanceledException) {
                return $"Error building patch: {ex.GetType().Name} — {ex.Message}";
            }

            if (Finish(method, body, dryRun, out var warning) is string error)
                return error;
            if (method.IsInstanceConstructor)
                warning += "\nWarning: the original base constructor call is gone; C# statements cannot express it. Use patch_il to keep it.";
            return dryRun
                ? $"[DRY RUN] Patch compile succeeded for {method.FullName}. New instruction count: {body.Instructions.Count}{warning}"
                : $"Patched method body: {method.FullName}{warning}";
        }

        [Description("Patch individual IL instructions of a method; works on obfuscated code where C# patching cannot. By default dryRun=true. One edit per line, using the IL_XXXX offsets shown by get_method_il: 'replace IL_0005 ldc.i4 42', 'insert IL_0005 ldstr \"hi\"' (placed before that offset; existing branches still land on the old instruction), 'nop IL_0005' or 'nop IL_0005-IL_000A'. All offsets refer to the method before this call. Operands: number, \"JSON string\", IL_XXXX (comma-separated for switch), argument/local index or V_1, and for members a metadata token (0x0A000012) or the full name as in 'System.Void System.Console::WriteLine(System.String)' if the module already references it. The result is checked for stack balance and control flow, and a patch that breaks the method is refused. Operand types are not verified.")]
        public string PatchIl(
            [Description("Method identifier: full name, token, or partial name")] string methodFullNameOrToken,
            [Description("Edits, one per line")] string edits,
            [Description("If true, only validates and previews without modifying IL")] bool dryRun = true,
            [Description("Optional assembly simple name to scope resolution when multiple binaries are loaded")] string? assemblyName = null) {

            if (string.IsNullOrWhiteSpace(edits))
                return "Error: edits is required.";
            if (FindMethod(methodFullNameOrToken, assemblyName, out var method) is string notFound)
                return notFound;

            var body = IlBody.Clone(method.Body, method);
            var changed = new List<Instruction>();
            var byOffset = body.Instructions.ToDictionary(i => i.Offset);
            var lineNumber = 0;
            foreach (var line in edits.Split('\n').Select(l => l.Trim())) {
                lineNumber++;
                if (line.Length == 0)
                    continue;
                try {
                    changed.AddRange(ApplyEdit(line, method, body, byOffset));
                }
                catch (Exception ex) when (ex is FormatException or OverflowException or JsonException) {
                    return $"Error in edit {lineNumber} ({line}): {ex.Message}";
                }
            }

            // Inserted code can push a short branch out of range.
            body.SimplifyBranches();
            body.OptimizeBranches();
            if (Finish(method, body, dryRun, out var warning) is string error)
                return error;

            var sb = new StringBuilder();
            sb.AppendLine(dryRun ? $"[DRY RUN] IL patch is valid for {method.FullName}." : $"Patched IL: {method.FullName}");
            sb.AppendLine($"Instructions: {body.Instructions.Count}, MaxStack: {body.MaxStack}. Changed (offsets after the patch):");
            foreach (var ins in changed)
                sb.AppendLine($"  {IlBody.Label(ins)}: {ins.OpCode.Name} {IlBody.FormatOperand(ins.Operand)}");
            return sb.ToString().TrimEnd() + warning;
        }

        /// <summary>Returns an error message, or null when <paramref name="method"/> is set and has a body.</summary>
        private string? FindMethod(string identifier, string? assemblyName, out MethodDef method) {
            method = null!;
            if (string.IsNullOrWhiteSpace(identifier))
                return "Error: methodFullNameOrToken is required.";
            if (_ctx.AssemblyLoader.GetDocuments().Count == 0)
                return "Error: DocumentService not available.";
            var found = _ctx.Resolver.ResolveMethodFlexible(identifier, assemblyName);
            if (found == null)
                return $"Method not found: {identifier}{(string.IsNullOrEmpty(assemblyName) ? "" : $" in assembly '{assemblyName}'")}";
            if (found.Body == null)
                return $"Method has no body: {found.FullName}";
            method = found;
            return null;
        }

        /// <summary>Checks the new body and, unless this is a dry run, installs it. Returns an error or null.</summary>
        private string? Finish(MethodDef method, CilBody body, bool dryRun, out string warning) {
            warning = "";
            var returnsValue = method.ReturnType.RemovePinnedAndModifiers()?.ElementType != ElementType.Void;
            body.UpdateInstructionOffsets();
            if (IlBody.Check(body, returnsValue, out var maxStack) is string problem) {
                // Obfuscators plant junk that fails this check but runs; don't blame the patch for it.
                if (IlBody.Check(method.Body, returnsValue, out _) is null)
                    return $"Error: the patch would break {method.FullName}: {problem}. Nothing was changed.";
                warning = $"\nWarning: this method already failed the IL check before the patch, so the patch could not be verified ({problem}).";
                maxStack = (ushort)Math.Min(body.MaxStack + 8, ushort.MaxValue);
            }
            body.MaxStack = maxStack;

            if (!dryRun) {
                method.Body = body;
                _ctx.TreeRefresh.RefreshAll();
            }
            return null;
        }

        // ---------------------------------------------------------------------------
        // patch_il edit parsing
        // ---------------------------------------------------------------------------

        private static readonly Regex s_edit = new(
            @"^(?<op>replace|insert|nop)\s+IL_(?<from>[0-9A-F]+)(\s*-\s*IL_(?<to>[0-9A-F]+))?(\s+(?<code>\S+)(\s+(?<arg>.+))?)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        private static readonly Dictionary<string, OpCode> s_opCodes = OpCodes.OneByteOpCodes.Concat(OpCodes.TwoByteOpCodes)
            .Where(o => o is not null && o.OpCodeType != OpCodeType.Nternal)
            .GroupBy(o => o.Name).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        private static IEnumerable<Instruction> ApplyEdit(string line, MethodDef method, CilBody body, Dictionary<uint, Instruction> byOffset) {
            var m = s_edit.Match(line);
            if (!m.Success)
                throw new FormatException("expected 'replace IL_XXXX opcode [operand]', 'insert IL_XXXX opcode [operand]' or 'nop IL_XXXX[-IL_XXXX]'");
            var op = m.Groups["op"].Value.ToLowerInvariant();
            var first = At(m.Groups["from"].Value, byOffset);
            var isRange = m.Groups["to"].Success;

            if (op == "nop") {
                if (m.Groups["code"].Success)
                    throw new FormatException("nop takes no opcode");
                var start = body.Instructions.IndexOf(first);
                var end = isRange ? body.Instructions.IndexOf(At(m.Groups["to"].Value, byOffset)) : start;
                if (end < start)
                    throw new FormatException("the range ends before it starts");
                var range = body.Instructions.Skip(start).Take(end - start + 1).ToList();
                foreach (var ins in range) {
                    ins.OpCode = OpCodes.Nop;
                    ins.Operand = null;
                }
                return range;
            }

            if (isRange)
                throw new FormatException("only nop accepts a range");
            if (!s_opCodes.TryGetValue(m.Groups["code"].Value, out var opCode))
                throw new FormatException($"unknown opcode '{m.Groups["code"].Value}'");
            var operand = ParseOperand(opCode, m.Groups["arg"].Value, method, body, byOffset);

            var target = first;
            if (op == "insert") {
                target = new Instruction();
                body.Instructions.Insert(body.Instructions.IndexOf(first), target);
            }
            target.OpCode = opCode;
            target.Operand = operand;
            return new[] { target };
        }

        private static Instruction At(string hexOffset, Dictionary<uint, Instruction> byOffset) =>
            byOffset.TryGetValue(uint.Parse(hexOffset, NumberStyles.HexNumber, CultureInfo.InvariantCulture), out var ins)
                ? ins : throw new FormatException($"no instruction starts at IL_{hexOffset}");

        private static object? ParseOperand(OpCode opCode, string text, MethodDef method, CilBody body, Dictionary<uint, Instruction> byOffset) {
            if (opCode.OperandType == OperandType.InlineNone)
                return text.Length == 0 ? null : throw new FormatException($"{opCode.Name} takes no operand");
            if (text.Length == 0)
                throw new FormatException($"{opCode.Name} needs an operand");

            Instruction Branch(string label) => label.StartsWith("IL_", StringComparison.OrdinalIgnoreCase)
                ? At(label.Substring(3), byOffset) : throw new FormatException($"'{label}' is not an IL_XXXX offset");

            switch (opCode.OperandType) {
            case OperandType.ShortInlineI:
                return opCode.Code == Code.Ldc_I4_S ? checked((sbyte)ParseInteger(text)) : (object)checked((byte)ParseInteger(text));
            case OperandType.InlineI: return checked((int)ParseInteger(text));
            case OperandType.InlineI8: return ParseInteger(text);
            case OperandType.ShortInlineR: return float.Parse(text, CultureInfo.InvariantCulture);
            case OperandType.InlineR: return double.Parse(text, CultureInfo.InvariantCulture);
            case OperandType.InlineString:
                return JsonSerializer.Deserialize<string>(text) ?? throw new FormatException("ldstr needs a string");
            case OperandType.InlineBrTarget:
            case OperandType.ShortInlineBrTarget:
                return Branch(text);
            case OperandType.InlineSwitch:
                return text.Split(',').Select(t => Branch(t.Trim())).ToArray();
            case OperandType.InlineVar:
            case OperandType.ShortInlineVar:
                return opCode.Code is Code.Ldarg or Code.Ldarg_S or Code.Ldarga or Code.Ldarga_S or Code.Starg or Code.Starg_S
                    ? Pick(method.Parameters, text, "A_", p => p.Name) : Pick(body.Variables, text, "V_", v => v.Name);
            case OperandType.InlineMethod:
                return FindMember(method, text) is IMethod { IsMethod: true } call ? call : throw NotA("method", text);
            case OperandType.InlineField:
                return FindMember(method, text) is IField { IsField: true } field ? field : throw NotA("field", text);
            case OperandType.InlineType:
                return FindMember(method, text) as ITypeDefOrRef ?? throw NotA("type", text);
            case OperandType.InlineTok:
                return FindMember(method, text) is IMemberRef member ? member : throw NotA("member", text);
            default:
                throw new FormatException($"{opCode.Name} is not supported");
            }
        }

        private static FormatException NotA(string kind, string text) =>
            new($"'{text}' is not a {kind} known to this module; use the token or full name shown by get_method_il");

        private static T Pick<T>(IList<T> items, string text, string prefix, Func<T, string?> name) where T : class {
            var digits = text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? text.Substring(prefix.Length) : text;
            if (int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                return index < items.Count ? items[index] : throw new FormatException($"index {index} is out of range (0-{items.Count - 1})");
            return items.FirstOrDefault(i => name(i) == text) ?? throw new FormatException($"no argument or local named '{text}'");
        }

        private static long ParseInteger(string text) {
            var negative = text.StartsWith('-');
            var digits = negative ? text.Substring(1) : text;
            if (!digits.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return long.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            var value = long.Parse(digits.Substring(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            return negative ? checked(-value) : value;
        }

        private static IMDTokenProvider? FindMember(MethodDef method, string text) {
            var module = method.Module;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) {
                var token = uint.Parse(text.Substring(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                return module.ResolveToken(token, GenericParamContext.Create(method));
            }

            var matches = module.GetTypes()
                .SelectMany(t => t.Methods.Cast<IMemberRef>().Concat(t.Fields).Append(t))
                .Where(d => d.FullName == text).Take(2).ToList();
            if (matches.Count > 1)
                throw new FormatException($"several members are named '{text}'; use the token");
            if (matches.Count == 1)
                return matches[0];
            return module is ModuleDefMD md
                ? md.GetMemberRefs().Cast<IMemberRef>().Concat(md.GetTypeRefs()).FirstOrDefault(r => r.FullName == text)
                : null;
        }
    }
}
