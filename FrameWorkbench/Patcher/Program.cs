using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mono.Cecil;
using Mono.Cecil.Cil;

const string layoutName = "画面调试";
const string outputTitle = "输出（Output）";
const string factory = "Microsoft.PIX.GpuCaptureDocumentFactory";
const string defaultsName = "Microsoft.PIX.Resources.DefaultLayouts.json";
const string pipeline = "Microsoft.PIX.PipelineView";

if (args.Length != 2)
    throw new ArgumentException("Usage: FrameWorkbench.Patcher <staged PIX directory> <workbench UI assembly>");

var target = Path.GetFullPath(args[0]);
var payload = Path.GetDirectoryName(Path.GetFullPath(args[1]))!;
string[] mcpFiles = ["FrameWorkbench.Mcp.exe", "FrameWorkbench.Mcp.dll", "FrameWorkbench.Mcp.deps.json", "FrameWorkbench.Mcp.runtimeconfig.json"];
foreach (var file in mcpFiles)
    if (!File.Exists(Path.Combine(payload, file)))
        throw new FileNotFoundException("Missing PIX Workbench MCP component.", file);
var uiPath = Path.Combine(target, "Microsoft.PIX.UI.dll");
var statePath = Path.Combine(target, "PIX on WindowsState", "WindowState.json");
using var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(target);
foreach (var framework in new[] { "Microsoft.WindowsDesktop.App", "Microsoft.NETCore.App" })
{
    var shared = Directory.GetParent(Path.TrimEndingDirectorySeparator(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory()))!.Parent!;
    var runtime = Directory.GetDirectories(Path.Combine(shared.FullName, framework), "10.*")
        .OrderByDescending(path => Version.Parse(Path.GetFileName(path))).First();
    resolver.AddSearchDirectory(runtime);
}
using var ui = ModuleDefinition.ReadModule(uiPath, new ReaderParameters { InMemory = true, AssemblyResolver = resolver });
using var helper = ModuleDefinition.ReadModule(args[1]);
var hooks = helper.GetType("FrameWorkbench.WorkbenchHooks");
var pipelineType = ui.GetType(pipeline);
Inject("OnApplyTemplate", "Attach");
Inject("OnSelectionChanged", "SelectionChanged");
Inject("OnActiveResourceListRequestCompleted", "ResourcesReady", OpCodes.Ldarg_1);
Inject("SelectGpuResourceBySlot", "NavigateToSlot", OpCodes.Ldarg_1);
Inject("OnSelectedGpuResourceChanged", "BindingSelected", OpCodes.Ldarg_3);
var stateView = ui.GetType("Microsoft.PIX.StateView");
Inject("OnApplyTemplate", "AttachWorkbenchPane", targetType: stateView);
ReturnIfHandled(stateView.Methods.Single(method => method.Name == "RequestStateData"), "IsWorkbenchPane");
Inject("SetTextureData", "TexturePresented", OpCodes.Ldarg_2, ui.GetType("Microsoft.PIX.TextureViewer"));

var completeResource = ui.GetType("Microsoft.PIX.GpuResourceView").Methods.Single(item => item.Name == "OnActiveResourceListRequestCompleted");
var resourceIl = completeResource.Body.GetILProcessor();
var nativeUpdate = completeResource.Body.Instructions.Single(item => item.Operand is MethodReference { Name: "UpdateGraphicsResource" });
var factoryArgument = nativeUpdate.Previous.Previous;
if (nativeUpdate.Previous.OpCode != OpCodes.Ldc_I4_0 || !factoryArgument.OpCode.Name.StartsWith("ldloc", StringComparison.Ordinal))
    throw new InvalidDataException("Unexpected PIX resource viewer call.");
var trackedFactory = ui.ImportReference(hooks.Methods.Single(item => item.Name == "GetTrackedFactory"));
resourceIl.InsertBefore(factoryArgument, resourceIl.Create(OpCodes.Ldarg_0));
resourceIl.InsertAfter(factoryArgument, resourceIl.Create(OpCodes.Call, trackedFactory));

var pixelHistory = ui.GetType("Microsoft.PIX.PixelHistoryView");
var updateHistorySelection = pixelHistory.Methods.Single(item =>
    item.Name == "UpdateGlobalResourceSelection" && item.Parameters.Count == 6);
ReturnIfHandled(updateHistorySelection, "NavigatePixelHistory", 1, 3, 5);
ReturnIfHandled(pixelHistory.Methods.Single(item => item.Name == "OnTreeGridMouseDoubleClick"), "IsEmbeddedPixelHistory");

var resource = ui.Resources.OfType<EmbeddedResource>().Single(item => item.Name == defaultsName);
using var reader = new StreamReader(resource.GetResourceStream());
var defaults = JsonNode.Parse(reader.ReadToEnd())!.AsArray();
var gpuDefaults = GpuLayouts(defaults)["DockingLayout"]!.AsArray();
var stock = StockLayout(gpuDefaults);
var template = MakeLayout(stock);
stock["IsDefault"] = false;
template["IsDefault"] = true;
template["Description"] = "纹理画布、着色器工作区、帧渲染流程图和事件浏览器";
gpuDefaults.Add(template);
ui.Resources[ui.Resources.IndexOf(resource)] = new EmbeddedResource(defaultsName, resource.Attributes,
    Encoding.UTF8.GetBytes(defaults.ToJsonString()));

var state = File.Exists(statePath)
    ? JsonNode.Parse(File.ReadAllText(statePath))!.AsObject()
    : new JsonObject { ["DockingMainWindow"] = new JsonObject { ["IsMaximized"] = true }, ["dockingLayouts"] = new JsonArray() };
var stateLayouts = state["dockingLayouts"]!.AsArray();
if (!stateLayouts.Any(IsGpuLayout))
    stateLayouts.Add(new JsonObject { ["DocumentFactoryName"] = factory, ["dockingLayout"] = new JsonArray(stock.DeepClone()) });

var gpuState = GpuLayouts(stateLayouts);
var savedLayouts = gpuState["dockingLayout"]!.AsArray();
savedLayouts.Add(MakeLayout(StockLayout(savedLayouts)));
gpuState["activeLayout"] = layoutName;

var temporary = uiPath + ".workbench.tmp";
ui.Write(temporary);
using (var verify = ModuleDefinition.ReadModule(temporary))
{
    if (verify.Mvid != ui.Mvid || !verify.AssemblyReferences.Any(item => item.Name == helper.Assembly.Name.Name))
        throw new InvalidDataException("Could not verify the PIX workbench hooks.");
}
Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
File.WriteAllText(statePath, state.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
File.Copy(args[1], Path.Combine(target, Path.GetFileName(args[1])));
foreach (var file in mcpFiles)
    File.Copy(Path.Combine(payload, file), Path.Combine(target, file));
File.Move(temporary, uiPath, overwrite: true);
Console.WriteLine("Installed the PIX frame workbench layout and UI hooks.");

void Inject(string methodName, string hookName, OpCode? loadArgument = null, TypeDefinition? targetType = null)
{
    var method = (targetType ?? pipelineType).Methods.Single(item => item.Name == methodName && item.HasBody);
    var hook = ui.ImportReference(hooks.Methods.Single(item => item.Name == hookName));
    var processor = method.Body.GetILProcessor();
    // The native request handler returns early for cancelled and superseded work. Hook only its successful callback path.
    var end = method.Body.Instructions.Last();
    if (end.OpCode != OpCodes.Ret)
        throw new InvalidDataException($"Unexpected epilogue for {method.FullName}.");
    // Replace the original return with the first instruction so existing branches to it still execute the hook.
    end.OpCode = OpCodes.Ldarg_0;
    if (loadArgument is { } opcode)
    {
        var argument = processor.Create(opcode);
        processor.InsertAfter(end, argument);
        end = argument;
    }
    var invoke = processor.Create(OpCodes.Call, hook);
    processor.InsertAfter(end, invoke);
    processor.InsertAfter(invoke, processor.Create(OpCodes.Ret));
}

bool IsGpuLayout(JsonNode? item) => item?["DocumentFactoryName"]?.GetValue<string>() == factory;

void ReturnIfHandled(MethodDefinition method, string hookName, params int[] parameters)
{
    var processor = method.Body.GetILProcessor();
    var entry = method.Body.Instructions[0];
    processor.InsertBefore(entry, processor.Create(OpCodes.Ldarg_0));
    foreach (var index in parameters)
        processor.InsertBefore(entry, processor.Create(OpCodes.Ldarg_S, method.Parameters[index]));
    var hook = ui.ImportReference(hooks.Methods.Single(item => item.Name == hookName));
    processor.InsertBefore(entry, processor.Create(OpCodes.Call, hook));
    processor.InsertBefore(entry, processor.Create(OpCodes.Brfalse_S, entry));
    processor.InsertBefore(entry, processor.Create(OpCodes.Ret));
}

JsonObject GpuLayouts(JsonArray layouts) => layouts.Single(IsGpuLayout)!.AsObject();
JsonObject StockLayout(JsonArray layouts) => layouts.Single(item => item?["Name"]?.GetValue<string>() == "Default")!.AsObject();

JsonObject MakeLayout(JsonObject stockLayout)
{
    var clone = (JsonObject)stockLayout.DeepClone();
    clone["Name"] = layoutName;
    clone["BasedOn"] = "Default";
    clone["Version"] = "5.2";
    var dock = clone["DockingPanel"]!;
    var tabs = dock["RootPanel"]!["$items"]![0]!["$items"]![0]!["$items"]!.AsArray();
    var stockPipeline = tabs.Single(tab => Descendants(tab!["LayoutRoot"])
        .Any(node => node["TypeFactoryName"]?.GetValue<string>() == pipeline))!.AsObject();
    var elements = Descendants(stockPipeline["LayoutRoot"]).Where(node => node.ContainsKey("TypeFactoryName")).ToArray();

    JsonObject Pane(string type, bool selected, string? title = null)
    {
        var pane = (JsonObject)elements.Single(node => node["TypeFactoryName"]!.GetValue<string>() == $"Microsoft.PIX.{type}").DeepClone();
        pane["ContentId"] = $"db{Guid.NewGuid():N}";
        pane["IsSelected"] = selected;
        pane.Remove("IsLastFocusedDocument");
        if (type is "GpuCaptureEventListView" or "PipelineView" && pane["ViewState"]?["ViewPanelStates"] is JsonObject states)
        {
            foreach (var state in states)
                state.Value!["IsOpen"] = false;
        }
        if (title != null)
            pane["Title"] = title;
        return pane;
    }

    JsonObject Column(string width, params JsonNode[] views) => new()
    {
        ["$type"] = "LayoutDocumentPane",
        ["DockWidth"] = width,
        ["$items"] = new JsonArray(views)
    };

    var workbench = (JsonObject)stockPipeline.DeepClone();
    workbench["Title"] = layoutName;
    workbench["ContentId"] = $"db{Guid.NewGuid():N}";
    workbench["IsSelected"] = true;
    workbench["IsLastFocusedDocument"] = true;
    workbench.Remove("LastActivationTimeStamp");
    var root = workbench["LayoutRoot"]!["RootPanel"]!;
    root["$items"] = new JsonArray(new JsonObject
    {
        ["$type"] = "LayoutDocumentPaneGroup",
        ["Orientation"] = "Vertical",
        ["$items"] = new JsonArray(
            new JsonObject
            {
                ["$type"] = "LayoutDocumentPane", ["DockHeight"] = "0.11*", ["DockMinHeight"] = "151",
                ["$items"] = new JsonArray(Pane("StateView", true, "资源时间线"))
            },
            new JsonObject
            {
                ["$type"] = "LayoutDocumentPaneGroup", ["Orientation"] = "Horizontal", ["DockHeight"] = "0.89*",
                ["$items"] = new JsonArray(
                    Column("0.24*", Pane("StateView", true, "事件浏览器")),
                    Column("0.57*", Pane("PipelineView", true, outputTitle), Pane("StateView", false, "帧渲染流程图"),
                        Pane("StateView", false, "着色器工作区")),
                    Column("0.19*", Pane("StateView", true, "纹理浏览"), Pane("StateView", false, "AI 对话"), Pane("GpuPipelineStateView", false),
                        Pane("D3DApiCallDetailsView", false), Pane("GpuResourceTableView", false)))
            })
    });

    foreach (var tab in tabs)
    {
        tab!.AsObject().Remove("IsSelected");
        tab.AsObject().Remove("IsLastFocusedDocument");
        tab.AsObject().Remove("LastActivationTimeStamp");
    }
    tabs.Insert(0, workbench);
    return clone;
}

static IEnumerable<JsonObject> Descendants(JsonNode? node)
{
    if (node is JsonObject obj)
    {
        yield return obj;
        foreach (var property in obj)
        foreach (var nested in Descendants(property.Value))
            yield return nested;
    }
    else if (node is JsonArray array)
    {
        foreach (var item in array)
        foreach (var nested in Descendants(item))
            yield return nested;
    }
}
