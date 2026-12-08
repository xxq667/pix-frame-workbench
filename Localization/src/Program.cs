using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Resources;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ICSharpCode.BamlDecompiler.Baml;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class Program
{
    private const string UiAssembly = "Microsoft.PIX.UI.dll";
    private const string BamlResources = "Microsoft.PIX.UI.g.resources";
    private const string SourceHash = "8E91231BCDAC8455017FD872CB7581FF4C6261B0B0F674061FDAD993C6BEDB1B";

    private sealed record Edit(string Resource, string Key, string English, string Chinese);
    private sealed record BamlEdit(string File, int Index, string English, string Chinese);
    private sealed record IlEdit(string Type, string Method, string English, string Chinese, string Anchor);
    private sealed record LayoutEdit(string Factory, string English, string Chinese);
    private sealed record Catalog(Edit[] Resources, BamlEdit[] Baml, IlEdit[] Il, LayoutEdit[] Layout);

    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 3 && args[0] == "inspect")
            {
                using var module = OpenSource(args[1]);
                Inventory(module, args[2]);
                return 0;
            }

            if (args.Length == 4 && args[0] == "apply")
            {
                if (Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[1])).Equals(
                    Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[3])), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Select a different destination from the original PIX folder.");
                using var module = OpenSource(args[1]);
                var catalog = JsonSerializer.Deserialize<Catalog>(File.ReadAllText(args[2]))
                    ?? throw new InvalidDataException("Missing translation catalog.");
                Apply(module, catalog, args[3]);
                return 0;
            }

            throw new ArgumentException("Usage: inspect <original PIX folder> <inventory folder> | apply <original PIX folder> <catalog.json> <copy PIX folder>");
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    private static ModuleDefinition OpenSource(string folder)
    {
        var version = XDocument.Load(Path.Combine(folder, "version.xml"));
        if ((string)version.Root?.Element("Version") != "2611.19" ||
            (string)version.Root?.Element("Build") != "WinPIX_release_2611.19001")
            throw new InvalidDataException("This catalog targets only PIX build WinPIX_release_2611.19001.");

        var path = Path.Combine(folder, UiAssembly);
        using var source = File.OpenRead(path);
        var hash = Convert.ToHexString(SHA256.HashData(source));
        if (!hash.Equals(SourceHash, StringComparison.Ordinal))
            throw new InvalidDataException($"Unexpected source SHA-256 for {UiAssembly}: {hash}");

        source.Position = 0;
        using var pe = new PEReader(source, PEStreamOptions.LeaveOpen);
        if (pe.PEHeaders.CorHeader?.ManagedNativeHeaderDirectory.Size != 0)
            throw new InvalidDataException("The assembly contains native managed code.");
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(folder);
        var runtimeDirectory = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var shared = Directory.GetParent(Path.TrimEndingDirectorySeparator(runtimeDirectory))!.Parent!.FullName;
        foreach (var framework in new[] { "Microsoft.WindowsDesktop.App", "Microsoft.NETCore.App" })
        {
            var versions = Directory.GetDirectories(Path.Combine(shared, framework), "10.*");
            var latest = versions.OrderByDescending(directory => Version.Parse(Path.GetFileName(directory))).FirstOrDefault()
                ?? throw new InvalidDataException($"Install .NET 10 runtime {framework}.");
            resolver.AddSearchDirectory(latest);
        }
        return ModuleDefinition.ReadModule(path, new ReaderParameters { InMemory = true, AssemblyResolver = resolver });
    }

    private static void Inventory(ModuleDefinition module, string folder)
    {
        Directory.CreateDirectory(folder);
        using var table = File.CreateText(Path.Combine(folder, "resources.tsv"));
        using var baml = File.CreateText(Path.Combine(folder, "baml.tsv"));
        using var il = File.CreateText(Path.Combine(folder, "il.tsv"));

        foreach (var resource in module.Resources.OfType<EmbeddedResource>().Where(r => r.Name.EndsWith(".resources", StringComparison.Ordinal)))
        {
            using var reader = new ResourceReader(resource.GetResourceStream());
            if (resource.Name == BamlResources)
            {
                foreach (var key in Keys(reader).Where(k => k.EndsWith(".baml", StringComparison.Ordinal)))
                    InspectBaml(reader, key, baml);
                continue;
            }

            foreach (var key in Keys(reader))
            {
                reader.GetResourceData(key, out var type, out var data);
                if (type == "ResourceTypeCode.String")
                    Row(table, resource.Name, key, ReadString(data));
            }
        }

        foreach (var type in module.GetTypes().OrderBy(t => t.FullName, StringComparer.Ordinal))
        foreach (var method in type.Methods.Where(m => m.HasBody))
        foreach (var instruction in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr))
            Row(il, type.FullName, method.Name, (string)instruction.Operand);
    }

    private static void InspectBaml(ResourceReader reader, string key, StreamWriter output)
    {
        var document = ReadBaml(reader, key);
        var attributes = document.OfType<AttributeInfoRecord>().ToDictionary(r => r.AttributeId, r => r.Name);
        var types = document.OfType<TypeInfoRecord>().ToDictionary(r => r.TypeId, r => r.TypeFullName);
        var names = new Stack<string>();
        for (int index = 0; index < document.Count; index++)
        {
            var record = document[index];
            if (record.Type is BamlRecordType.ElementStart or BamlRecordType.NamedElementStart)
            {
                var element = (ElementStartRecord)record;
                names.Push(types.GetValueOrDefault(element.TypeId, "#" + (short)element.TypeId));
            }
            if (record.Type == BamlRecordType.ElementEnd && names.Count > 0)
                names.Pop();

            var value = GetText(record);
            if (string.IsNullOrWhiteSpace(value))
                continue;

            string kind = record switch
            {
                PropertyRecord property => attributes.GetValueOrDefault(property.AttributeId, "#" + (short)property.AttributeId),
                _ => record.Type.ToString()
            };
            Row(output, key, index.ToString(CultureInfo.InvariantCulture), names.TryPeek(out var name) ? name : "", kind, value);
        }
    }

    private static void Apply(ModuleDefinition module, Catalog catalog, string targetFolder)
    {
        var destination = Path.Combine(targetFolder, UiAssembly);
        if (!File.Exists(destination) || Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(destination))) != SourceHash)
            throw new InvalidDataException("The destination must be a separate, unmodified copy of PIX.");

        var resources = catalog.Resources.GroupBy(edit => edit.Resource)
            .ToDictionary(group => group.Key, group => group.ToDictionary(edit => edit.Key, StringComparer.Ordinal), StringComparer.Ordinal);
        var baml = catalog.Baml.GroupBy(edit => edit.File)
            .ToDictionary(group => group.Key, group => group.ToDictionary(edit => edit.Index), StringComparer.Ordinal);
        var resourcesToWrite = new HashSet<string>(resources.Keys, StringComparer.Ordinal);
        if (baml.Count > 0)
            resourcesToWrite.Add(BamlResources);

        foreach (var name in resourcesToWrite)
        {
            var resource = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == name);
            using var reader = new ResourceReader(resource.GetResourceStream());
            using var bytes = new MemoryStream();
            using var writer = new ResourceWriter(bytes);
            foreach (var key in Keys(reader))
            {
                reader.GetResourceData(key, out var type, out var payload);
                if (resources.TryGetValue(name, out var edits) && edits.Remove(key, out var edit))
                {
                    if (type != "ResourceTypeCode.String" || ReadString(payload) != edit.English)
                        throw new InvalidDataException($"String mismatch: {name}/{key}");
                    ValidateText(edit.English, edit.Chinese);
                    writer.AddResource(key, edit.Chinese);
                }
                else if (name == BamlResources && baml.Remove(key, out var markupEdits))
                {
                    var document = ReadBaml(reader, key);
                    using var baseline = new MemoryStream();
                    BamlWriter.WriteDocument(document, baseline);
                    if (!baseline.ToArray().AsSpan().SequenceEqual(payload.AsSpan(4)))
                        throw new InvalidDataException($"BAML is not byte-identical after an unmodified round trip: {key}");

                    foreach (var pair in markupEdits)
                    {
                        var markup = pair.Value;
                        if (GetText(document[markup.Index]) != markup.English)
                            throw new InvalidDataException($"BAML mismatch: {key}/{markup.Index}");
                        ValidateText(markup.English, markup.Chinese);
                        SetText(document[markup.Index], markup.Chinese);
                    }

                    using var localized = new MemoryStream();
                    BamlWriter.WriteDocument(document, localized);
                    localized.Position = 0;
                    var reopened = BamlReader.ReadDocument(localized, CancellationToken.None);
                    foreach (var pair in markupEdits)
                    {
                        if (GetText(reopened[pair.Key]) != pair.Value.Chinese)
                            throw new InvalidDataException($"BAML readback mismatch: {key}/{pair.Key}");
                    }
                    writer.AddResource(key, new MemoryStream(localized.ToArray()), true);
                }
                else
                {
                    writer.AddResourceData(key, type, payload);
                }
            }
            writer.Generate();
            var index = module.Resources.IndexOf(resource);
            module.Resources[index] = new EmbeddedResource(name, resource.Attributes, bytes.ToArray());
        }

        if (resources.Values.Any(edits => edits.Count > 0) || baml.Count > 0)
            throw new InvalidDataException("One or more catalog entries were not applied.");

        var types = module.GetTypes().ToDictionary(t => t.FullName, StringComparer.Ordinal);
        foreach (var edit in catalog.Il)
        {
            ValidateText(edit.English, edit.Chinese);
            var matches = types[edit.Type].Methods.Where(m => m.Name == edit.Method && m.HasBody)
                .SelectMany(m => FindLiterals(m, edit)).ToArray();
            if (matches.Length != 1)
                throw new InvalidDataException($"Expected one matching UI string in {edit.Type}::{edit.Method}: {edit.English}");
            matches[0].Operand = edit.Chinese;
        }

        LocalizeGpuColumnDisplay(module, types);
        PreservePanelStateKeys(module, types, catalog);

        const string defaultLayout = "Microsoft.PIX.Resources.DefaultLayouts.json";
        var defaultResource = module.Resources.OfType<EmbeddedResource>().Single(r => r.Name == defaultLayout);
        using var defaultReader = new StreamReader(defaultResource.GetResourceStream());
        var localizedDefaults = TranslateLayouts(defaultReader.ReadToEnd(), catalog.Layout, out var defaultCount);
        if (defaultCount == 0)
            throw new InvalidDataException("No default GPU capture titles matched the layout catalog.");
        var defaultIndex = module.Resources.IndexOf(defaultResource);
        module.Resources[defaultIndex] = new EmbeddedResource(defaultLayout, defaultResource.Attributes,
            System.Text.Encoding.UTF8.GetBytes(localizedDefaults));

        var statePath = Path.Combine(targetFolder, "PIX on WindowsState", "WindowState.json");
        var localizedState = File.Exists(statePath)
            ? TranslateLayouts(File.ReadAllText(statePath), catalog.Layout, out _)
            : null;

        var temporary = destination + ".localized.tmp";
        try
        {
            module.Write(temporary);
            using (var reopened = ModuleDefinition.ReadModule(temporary))
            {
                if (reopened.Mvid != module.Mvid)
                    throw new InvalidDataException("Module identifier changed.");
                foreach (var name in resourcesToWrite)
                {
                    var written = reopened.Resources.OfType<EmbeddedResource>().Single(r => r.Name == name);
                    using var check = new ResourceReader(written.GetResourceStream());
                    var count = Keys(check).Count();
                    if (count == 0)
                        throw new InvalidDataException($"Written resource container is empty: {name}");
                }
            }
            if (localizedState != null)
            {
                var stateTemporary = statePath + ".localized.tmp";
                try
                {
                    File.WriteAllText(stateTemporary, localizedState);
                    File.Move(stateTemporary, statePath, overwrite: true);
                }
                finally
                {
                    File.Delete(stateTemporary);
                }
            }
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }

        Console.WriteLine($"Localized {catalog.Resources.Length} resource strings, {catalog.Baml.Length} BAML records, {catalog.Il.Length} UI literals.");
    }

    private static void PreservePanelStateKeys(ModuleDefinition module, Dictionary<string, TypeDefinition> types,
        Catalog catalog)
    {
        // PIX keys pane state by the original English view title and panel title.
        // Only the state lookup uses the original names. The WPF titles stay localized.
        var viewFrame = types["Microsoft.PIX.PixViewFrame"];
        var normalize = new MethodDefinition("OriginalLayoutTitle",
            MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig, module.TypeSystem.String);
        normalize.Parameters.Add(new ParameterDefinition("displayTitle", ParameterAttributes.None, module.TypeSystem.String));
        viewFrame.Methods.Add(normalize);
        var translations = catalog.Layout.Select(edit => (edit.Chinese, edit.English))
            .Concat(catalog.Resources.Where(edit => edit.Key.StartsWith("ViewPanel", StringComparison.Ordinal) || edit.Key == "Counters")
                .Select(edit => (edit.Chinese, edit.English)))
            .Distinct()
            .ToDictionary(edit => edit.Chinese, edit => edit.English, StringComparer.Ordinal);

        var body = normalize.Body.GetILProcessor();
        var equality = StringEquality(module);
        foreach (var (chinese, english) in translations)
        {
            var next = body.Create(OpCodes.Nop);
            body.Emit(OpCodes.Ldarg_0);
            body.Emit(OpCodes.Ldstr, chinese);
            body.Emit(OpCodes.Call, equality);
            body.Emit(OpCodes.Brfalse_S, next);
            body.Emit(OpCodes.Ldstr, english);
            body.Emit(OpCodes.Ret);
            body.Append(next);
        }
        body.Emit(OpCodes.Ldarg_0);
        body.Emit(OpCodes.Ret);

        AddCanonicalTitleCall(viewFrame, "SetStateBindings", "Microsoft.PIX.ViewSource", normalize);
        AddCanonicalTitleCall(viewFrame, "SetStateBindings", "Microsoft.PIX.ViewPanel", normalize);
        AddCanonicalTitleCall(types["Microsoft.PIX.BufferViewerCtrl"], "RestoreUIState", "Microsoft.PIX.ViewPanel", normalize);
    }

    private static void AddCanonicalTitleCall(TypeDefinition type, string methodName, string titleOwner, MethodDefinition normalize)
    {
        var method = type.Methods.Single(candidate => candidate.Name == methodName && candidate.HasBody);
        var title = method.Body.Instructions.Single(instruction => instruction.Operand is MethodReference called &&
            called.DeclaringType.FullName == titleOwner && called.Name == "get_Title");
        var processor = method.Body.GetILProcessor();
        processor.InsertAfter(title, processor.Create(OpCodes.Call, normalize));
    }

    private static MethodReference StringEquality(ModuleDefinition module)
    {
        var equality = new MethodReference("op_Equality", module.TypeSystem.Boolean, module.TypeSystem.String);
        equality.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        equality.Parameters.Add(new ParameterDefinition(module.TypeSystem.String));
        return equality;
    }

    private static void LocalizeGpuColumnDisplay(ModuleDefinition module, Dictionary<string, TypeDefinition> types)
    {
        // These getters supply the WPF header and tooltip. The counter name used by
        // the engine, saved counter sets, and filter expressions remains untouched.
        var identifier = types["Microsoft.PIX.CounterIdentifier"];
        var engineCounter = types["Microsoft.PIX.EngineSuppliedCounterDescriptor"];
        PatchDisplayGetter(module, identifier, "get_WrappableName",
        [
            ("Name", "名称"),
            ("Global ID", "全局 ID"),
            ("Queue ID", "队列 ID"),
            ("EOP to EOP Duration (ns)", "EOP→EOP 耗时 (ns)"),
            ("TOP to EOP Duration (ns)", "TOP→EOP 耗时 (ns)")
        ]);
        PatchDisplayGetter(module, engineCounter, "get_Description",
        [
            ("EOP to EOP Duration (ns)",
                "EOP to EOP Duration (ns)\n同一队列中，上一个事件的管线结束点到当前事件结束点的间隔，以纳秒计。"),
            ("TOP to EOP Duration (ns)",
                "TOP to EOP Duration (ns)\n从当前事件进入 GPU 管线到执行结束的时间，以纳秒计。与其他事件重叠的时间也包含在内。")
        ]);
    }

    private static void PatchDisplayGetter(ModuleDefinition module, TypeDefinition type, string getterName,
        (string English, string Chinese)[] translations)
    {
        var getter = type.Methods.Single(method => method.Name == getterName && method.HasBody);
        var original = getter.Body.Instructions[0];
        var nameGetter = type.Methods.Single(method => method.Name == "get_Name");
        var stringEquals = StringEquality(module);

        var il = getter.Body.GetILProcessor();
        foreach (var (english, chinese) in translations)
        {
            var next = il.Create(OpCodes.Nop);
            il.InsertBefore(original, il.Create(OpCodes.Ldarg_0));
            il.InsertBefore(original, il.Create(OpCodes.Call, nameGetter));
            il.InsertBefore(original, il.Create(OpCodes.Ldstr, english));
            il.InsertBefore(original, il.Create(OpCodes.Call, stringEquals));
            il.InsertBefore(original, il.Create(OpCodes.Brfalse_S, next));
            il.InsertBefore(original, il.Create(OpCodes.Ldstr, chinese));
            il.InsertBefore(original, il.Create(OpCodes.Ret));
            il.InsertBefore(original, next);
        }
    }

    private static IEnumerable<Instruction> FindLiterals(MethodDefinition method, IlEdit edit)
    {
        var literals = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr).ToArray();
        for (int index = 0; index < literals.Length; index++)
        {
            if ((string)literals[index].Operand != edit.English)
                continue;
            if (edit.Anchor == null || (index >= 2 && (string)literals[index - 2].Operand == edit.Anchor))
                yield return literals[index];
        }
    }

    private static string TranslateLayouts(string source, LayoutEdit[] edits, out int count)
    {
        var root = JsonNode.Parse(source) ?? throw new InvalidDataException("Empty layout JSON.");
        var translations = edits.ToDictionary(e => (e.Factory, e.English), e => e.Chinese);
        int total = 0;
        foreach (var entry in root as JsonArray ?? root["dockingLayouts"]?.AsArray() ?? throw new InvalidDataException("No PIX docking layouts."))
        {
            var factory = entry?["DocumentFactoryName"]?.GetValue<string>();
            if (factory is "Microsoft.PIX.GpuCaptureDocumentFactory" or "Microsoft.PIX.ShaderAnalysisDocumentFactory")
                TranslateTitles(entry, translations, ref total);
        }
        count = total;
        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
    }

    private static void TranslateTitles(JsonNode node, Dictionary<(string, string), string> translations, ref int count)
    {
        if (node is JsonObject element)
        {
            var factory = element["TypeFactoryName"]?.GetValue<string>();
            var title = element["Title"]?.GetValue<string>();
            if (factory != null && title != null && translations.TryGetValue((factory, title), out var translated))
            {
                element["Title"] = translated;
                count++;
            }

            foreach (var child in element.Select(pair => pair.Value))
                TranslateTitles(child, translations, ref count);
        }
        else if (node is JsonArray children)
        {
            foreach (var child in children)
                TranslateTitles(child, translations, ref count);
        }
    }

    private static IEnumerable<string> Keys(ResourceReader reader)
    {
        var enumerator = reader.GetEnumerator();
        var keys = new List<string>();
        while (enumerator.MoveNext())
            keys.Add((string)enumerator.Key);
        keys.Sort(StringComparer.Ordinal);
        return keys;
    }

    private static BamlDocument ReadBaml(ResourceReader reader, string key)
    {
        reader.GetResourceData(key, out var type, out var data);
        if (type != "ResourceTypeCode.Stream" || data.Length < 4 ||
            System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(data) != data.Length - 4)
            throw new InvalidDataException($"Invalid BAML wrapper: {key}");
        using var stream = new MemoryStream(data, 4, data.Length - 4);
        return BamlReader.ReadDocument(stream, CancellationToken.None);
    }

    private static string ReadString(byte[] data)
    {
        using var stream = new MemoryStream(data);
        using var reader = new BinaryReader(stream);
        return reader.ReadString();
    }

    private static string GetText(BamlRecord record) => record switch
    {
        PropertyRecord property => property.Value,
        TextRecord text => text.Value,
        _ => null
    };

    private static void SetText(BamlRecord record, string value)
    {
        switch (record)
        {
            case PropertyRecord property:
                property.Value = value;
                break;
            case TextRecord text:
                text.Value = value;
                break;
            default:
                throw new InvalidDataException($"Unsupported BAML record: {record.Type}");
        }
    }

    private static void ValidateText(string english, string chinese)
    {
        if (string.IsNullOrWhiteSpace(chinese) || english == chinese)
            throw new InvalidDataException($"Missing or unchanged translation: {english}");

        static IEnumerable<string> Placeholders(string value) =>
            Regex.Matches(value, @"\{\d+(?:,[^{}:]+)?(?::[^{}]+)?\}").Select(m => m.Value).Order(StringComparer.Ordinal);

        if (!Placeholders(english).SequenceEqual(Placeholders(chinese), StringComparer.Ordinal))
            throw new InvalidDataException($"Changed format placeholders: {english} -> {chinese}");
    }

    private static void Row(StreamWriter output, params string[] fields) =>
        output.WriteLine(string.Join('\t', fields.Select(field => field.Replace("\\", "\\\\").Replace("\r", "\\r").Replace("\n", "\\n").Replace("\t", "\\t"))));
}
