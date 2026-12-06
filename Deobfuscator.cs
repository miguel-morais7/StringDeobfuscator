using System.IO;
using System.Reflection;
using dnlib.DotNet;
using dnlib.DotNet.Emit;

namespace StringDeobfuscator;

public record DeobfuscationResult(int PatchCount, int ResourcesRemoved, int ObfuscatorTypeCount);

public static class Deobfuscator
{
    public static DeobfuscationResult Deobfuscate(string dllPath, string outputPath)
    {
        // Step 1: Discover the string accessor method by structural analysis.
        // The obfuscator's accessor is a static string(int) method called from many
        // sites with a constant integer argument (ldc.i4 + call pattern).
        string? accessorTypeName = null;
        string? accessorMethodName = null;
        var candidateAccessors = new List<(string typeName, string methodName, uint mdToken)>();

        using (var scanModule = ModuleDefMD.Load(dllPath))
        {
            // Find all static string(int) methods across the entire assembly
            foreach (var type in scanModule.GetTypes())
            {
                foreach (var m in type.Methods.Where(m => m.IsStatic && m.HasBody))
                {
                    if (m.ReturnType.FullName == "System.String" &&
                        m.Parameters.Count(p => !p.IsHiddenThisParameter) == 1 &&
                        m.Parameters.Where(p => !p.IsHiddenThisParameter).First().Type.FullName == "System.Int32")
                    {
                        candidateAccessors.Add((type.Name.String, m.Name.String, m.MDToken.Raw));
                    }
                }
            }

            if (candidateAccessors.Count == 0)
                throw new InvalidOperationException("No string accessor method found (no static string(int) method in the assembly).");

            // Score each candidate by counting ldc.i4+call pattern hits (single IL walk)
            var constantCallCounts = candidateAccessors.ToDictionary(c => c.mdToken, c => 0);

            foreach (var type in scanModule.GetTypes())
            {
                foreach (var method in type.Methods.Where(m => m.HasBody))
                {
                    var instructions = method.Body.Instructions;
                    for (int i = 1; i < instructions.Count; i++)
                    {
                        if (instructions[i].OpCode == OpCodes.Call &&
                            instructions[i].Operand is IMethod called &&
                            constantCallCounts.ContainsKey(called.MDToken.Raw) &&
                            GetLdcI4Value(instructions[i - 1]) != null)
                        {
                            constantCallCounts[called.MDToken.Raw]++;
                        }
                    }
                }
            }

            var best = constantCallCounts.OrderByDescending(kv => kv.Value).First();
            if (best.Value < 2)
                throw new InvalidOperationException("No obfuscated string accessor found (no static string(int) method with enough constant-call patterns).");

            var bestCandidate = candidateAccessors.First(c => c.mdToken == best.Key);
            accessorTypeName = bestCandidate.typeName;
            accessorMethodName = bestCandidate.methodName;
        }

        // Step 2: Scan IL to collect all unique offsets
        var patchModule = ModuleDefMD.Load(dllPath);

        MethodDef? accessorMethodDef = null;
        foreach (var type in patchModule.Types.Where(t => t.Name.String == accessorTypeName))
        {
            accessorMethodDef = type.Methods.FirstOrDefault(m =>
                m.Name.String == accessorMethodName && m.IsStatic);
            if (accessorMethodDef != null) break;
        }

        if (accessorMethodDef == null)
            throw new InvalidOperationException("Could not find accessor method in patch module.");

        var allOffsets = new HashSet<int>();
        foreach (var type in patchModule.GetTypes())
        {
            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                var instructions = method.Body.Instructions;
                for (int i = 1; i < instructions.Count; i++)
                {
                    var instr = instructions[i];
                    if (instr.OpCode != OpCodes.Call || instr.Operand is not IMethod called ||
                        called.MDToken != accessorMethodDef.MDToken)
                        continue;

                    int? offset = GetLdcI4Value(instructions[i - 1]);
                    if (offset != null)
                        allOffsets.Add(offset.Value);
                }
            }
        }

        // Step 3: Resolve strings via reflection.
        // The target's dependencies (e.g. OutSystems.RuntimeCommon) live next to it
        // in the Service Studio folder, so probe that folder when .NET can't resolve them.
        var strings = new Dictionary<int, string>();
        ResolveEventHandler? resolver = null;
        if (Path.GetDirectoryName(dllPath) is { } dllDir)
        {
            resolver = (_, e) =>
            {
                var simpleName = new AssemblyName(e.Name).Name + ".dll";
                var candidate = Path.Combine(dllDir, simpleName);
                return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
            };
            AppDomain.CurrentDomain.AssemblyResolve += resolver;
        }
        try
        {

        var asm = Assembly.LoadFrom(dllPath);
        Type[] loadedTypes;
        string[]? loadErrors = null;
        try
        {
            loadedTypes = asm.GetTypes();
        }
        catch (ReflectionTypeLoadException ex)
        {
            loadedTypes = ex.Types.Where(t => t != null).ToArray()!;
            loadErrors = ex.LoaderExceptions.Take(3).Select(e => e?.Message ?? "?").ToArray();
        }

        // Obfuscated type/method names can contain non-ASCII characters that don't
        // round-trip between dnlib's UTF-8 strings and reflection type names, so
        // resolve the accessor by method name + signature across all loaded types
        // instead of looking the declaring type up by name.
        const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        var runtimeAccessorMethod = loadedTypes
            .Select(t => t.GetMethod(accessorMethodName, flags))
            .FirstOrDefault(m => m != null)
            ?? loadedTypes.SelectMany(t => t.GetMethods(flags))
                .FirstOrDefault(m => m.ReturnType == typeof(string) &&
                    m.GetParameters() is { Length: 1 } ps && ps[0].ParameterType == typeof(int))
            ?? throw new InvalidOperationException(
                $"Accessor method '{accessorMethodName}' not found among {loadedTypes.Length} loaded types." +
                (loadErrors != null ? " Load errors: " + string.Join(" | ", loadErrors) : ""));

        foreach (int offset in allOffsets.OrderBy(o => o))
        {
            try
            {
                string? result = (string?)runtimeAccessorMethod.Invoke(null, new object[] { offset });
                if (result != null)
                    strings[offset] = result;
            }
            catch
            {
                // Skip unresolvable offsets
            }
        }

        }
        finally
        {
            if (resolver != null)
                AppDomain.CurrentDomain.AssemblyResolve -= resolver;
        }

        // Step 4: Patch IL
        int patchCount = 0;
        foreach (var type in patchModule.GetTypes())
        {
            foreach (var method in type.Methods.Where(m => m.HasBody))
            {
                var instructions = method.Body.Instructions;
                for (int i = 1; i < instructions.Count; i++)
                {
                    var instr = instructions[i];
                    if (instr.OpCode != OpCodes.Call || instr.Operand is not IMethod called ||
                        called.MDToken != accessorMethodDef.MDToken)
                        continue;

                    int? offset = GetLdcI4Value(instructions[i - 1]);
                    if (offset == null) continue;

                    if (strings.TryGetValue(offset.Value, out string? str))
                    {
                        instructions[i - 1].OpCode = OpCodes.Nop;
                        instructions[i - 1].Operand = null;
                        instr.OpCode = OpCodes.Ldstr;
                        instr.Operand = str;
                        patchCount++;
                    }
                }
            }
        }

        // Step 5: Remove encrypted resources
        var embeddedResources = patchModule.Resources.OfType<EmbeddedResource>().ToList();
        var resToRemove = new List<EmbeddedResource>();
        foreach (var res in embeddedResources)
        {
            var data = res.CreateReader().ReadRemainingBytes();
            bool isStandardResources = data.Length >= 4 && data[0] == 0xCE && data[1] == 0xCA && data[2] == 0xEF && data[3] == 0xBE;
            if (!isStandardResources)
                resToRemove.Add(res);
        }
        foreach (var res in resToRemove)
            patchModule.Resources.Remove(res);

        // Step 6: Save
        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        patchModule.Write(outputPath);

        return new DeobfuscationResult(patchCount, resToRemove.Count, 1);
    }

    private static int? GetLdcI4Value(Instruction instr)
    {
        if (instr.OpCode == OpCodes.Ldc_I4) return (int)instr.Operand;
        if (instr.OpCode == OpCodes.Ldc_I4_S) return (sbyte)instr.Operand;
        if (instr.OpCode == OpCodes.Ldc_I4_0) return 0;
        if (instr.OpCode == OpCodes.Ldc_I4_1) return 1;
        if (instr.OpCode == OpCodes.Ldc_I4_2) return 2;
        if (instr.OpCode == OpCodes.Ldc_I4_3) return 3;
        if (instr.OpCode == OpCodes.Ldc_I4_4) return 4;
        if (instr.OpCode == OpCodes.Ldc_I4_5) return 5;
        if (instr.OpCode == OpCodes.Ldc_I4_6) return 6;
        if (instr.OpCode == OpCodes.Ldc_I4_7) return 7;
        if (instr.OpCode == OpCodes.Ldc_I4_8) return 8;
        if (instr.OpCode == OpCodes.Ldc_I4_M1) return -1;
        return null;
    }
}
