using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal sealed partial class EventNavigation
{
    private readonly Dictionary<(int? Mod, uint Event, ulong Resource, string Stage), string> researchIL = [];

    internal static JsonObject ReadScalar(byte[] bytes, int offset, string scalar)
    {
        int length = scalar switch { "f16" or "i16" => 2, "f32" or "i32" => 4, "f64" or "i64" => 8, _ => 0 };
        if (length == 0 || offset < 0 || offset > bytes.Length - length || offset % length != 0)
            return new JsonObject { ["unavailable"] = "只支持已定位、对齐且范围内的标量。" };
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        string raw = length switch
        {
            2 => BitConverter.ToUInt16(bytes, offset).ToString("X4", invariant),
            4 => BitConverter.ToUInt32(bytes, offset).ToString("X8", invariant),
            _ => BitConverter.ToUInt64(bytes, offset).ToString("X16", invariant),
        };
        var word = new JsonObject { ["rawBits"] = raw, ["viewByteOffset"] = offset, ["scalar"] = scalar };
        if (scalar.StartsWith('f'))
            word["value"] = length switch
            {
                2 => ((float)BitConverter.ToHalf(bytes, offset)).ToString("R", invariant),
                4 => BitConverter.ToSingle(bytes, offset).ToString("R", invariant),
                _ => BitConverter.ToDouble(bytes, offset).ToString("R", invariant),
            };
        else
        {
            word["unsigned"] = Convert.ToUInt64(raw, 16).ToString(invariant);
            word["signed"] = length switch
            {
                2 => BitConverter.ToInt16(bytes, offset).ToString(invariant),
                4 => BitConverter.ToInt32(bytes, offset).ToString(invariant),
                _ => BitConverter.ToInt64(bytes, offset).ToString(invariant),
            };
        }
        return word;
    }

    internal static bool ResearchSlotMatches(SampleBinding binding, string slot, string? stage, uint space)
    {
        var pos = binding.Position;
        if (stage != null && pos != null && !pos.Stage.EndsWith("_" + stage, StringComparison.OrdinalIgnoreCase) &&
            !pos.Stage.EndsWith("_OM", StringComparison.Ordinal)) return false;
        if ((pos?.Space ?? 0) != space) return false;
        if (binding.Slot.Equals(slot, StringComparison.OrdinalIgnoreCase)) return true;
        string id = binding.Slot.Split(',')[0].Split('·')[0].Replace(" ", "", StringComparison.Ordinal);
        id = Regex.Replace(id, @"^(VS|PS|HS|DS|GS|AS|MS|CS)(?=[tusb]\d)", "", RegexOptions.IgnoreCase);
        id = Regex.Replace(id, "^CBV", "cb", RegexOptions.IgnoreCase);
        return id.Equals(slot, StringComparison.OrdinalIgnoreCase);
    }

    internal static JsonNode StudyEvidencePage(StudyData data, string? topic, int offset, int count)
    {
        var rows = new List<object>();
        foreach (var t in data.Topics.Where(t => topic == null || topic == t.Name))
        {
            rows.Add(new { kind = "topic", t.Name, t.Notes, t.Experiment, t.Image,
                pins = t.Pins.Count, excluded = t.Excluded.Count });
            rows.AddRange(t.Pins.Select(place => new { kind = "pin", t.Name, place }));
        }
        foreach (var note in data.Aliases.Values)
            rows.Add(new { kind = "channelNote", note.Name, note.Place, note.Evidence, note.Signature, note.Anchor,
                grade = note.EvidenceGrade, note.Verified, note.GradeLabel });
        return JsonSerializer.SerializeToNode(new
        {
            capture = data.Capture, temporary = data.Capture.Length == 0, noteScope = "capture",
            total = rows.Count, offset, nextOffset = offset < rows.Count - count ? (int?)(offset + count) : null,
            items = rows.Skip(offset).Take(count),
            caution = "旧手工标注未分级。Shader 和实验级别由记录人声明，引用需独立核实。",
        }, FrameFlowText.Json)!;
    }
}
