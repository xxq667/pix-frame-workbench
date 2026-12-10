using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FrameWorkbench;

internal static class PixUnrealRecipe
{
    internal static JsonObject Describe() => JsonNode.Parse("""
    {
      "type":"object","required":["meshes","materials","camera"],"additionalProperties":false,
      "description":"Transforms use UE centimeters and roll, pitch, yaw degrees. Mesh files retain their captured object-space attributes. Specify their scale, orientation and placement explicitly. Texture roles describe how UE should interpret the imported pixels.",
      "properties":{
        "meshes":{"type":"array","minItems":1,"maxItems":32,"items":{"$ref":"#/$defs/mesh"}},
        "textures":{"type":"array","maxItems":32,"items":{"$ref":"#/$defs/texture"}},
        "materials":{"type":"array","minItems":1,"maxItems":32,"items":{"$ref":"#/$defs/material"}},
        "camera":{"$ref":"#/$defs/camera"},
        "lights":{"type":"array","maxItems":16,"items":{"$ref":"#/$defs/light"}},
        "width":{"type":"integer","minimum":16,"maximum":4096,"default":512},
        "height":{"type":"integer","minimum":16,"maximum":4096,"default":512},
        "exposure":{"type":"number","minimum":-16,"maximum":16,"default":0,"description":"Manual exposure compensation in EV."},
        "outputs":{"type":"array","minItems":1,"maxItems":2,"uniqueItems":true,"default":["final","hdr"],"items":{"type":"string","enum":["final","hdr"]}}
      },
      "$defs":{
        "id":{"type":"string","pattern":"^[A-Za-z][A-Za-z0-9_]{0,47}$"},
        "export":{"type":"string","pattern":"^[A-F0-9]{64}$"},
        "v3":{"type":"array","minItems":3,"maxItems":3,"items":{"type":"number","minimum":-100000000,"maximum":100000000}},
        "mesh":{"type":"object","required":["id","exportId","material"],"additionalProperties":false,"properties":{
          "id":{"$ref":"#/$defs/id"},"exportId":{"$ref":"#/$defs/export"},"material":{"$ref":"#/$defs/id"},
          "location":{"$ref":"#/$defs/v3"},"rotation":{"$ref":"#/$defs/v3"},"scale":{"$ref":"#/$defs/v3"}
        }},
        "texture":{"type":"object","required":["id","exportId","role"],"additionalProperties":false,"properties":{
          "id":{"$ref":"#/$defs/id"},"exportId":{"$ref":"#/$defs/export"},
          "role":{"type":"string","enum":["color","linear","normal"]},
          "addressX":{"type":"string","enum":["wrap","clamp","mirror"]},"addressY":{"type":"string","enum":["wrap","clamp","mirror"]},
          "filter":{"type":"string","enum":["nearest","bilinear","trilinear"]}
        }},
        "camera":{"type":"object","required":["location","rotation"],"additionalProperties":false,"properties":{
          "location":{"$ref":"#/$defs/v3"},"rotation":{"$ref":"#/$defs/v3"},"fov":{"type":"number","minimum":1,"maximum":170,"default":60}
        }},
        "light":{"type":"object","required":["id","type","intensity"],"additionalProperties":false,"properties":{
          "id":{"$ref":"#/$defs/id"},"type":{"type":"string","enum":["directional","point","spot"]},
          "location":{"$ref":"#/$defs/v3"},"rotation":{"$ref":"#/$defs/v3"},"color":{"$ref":"#/$defs/v3"},
          "intensity":{"type":"number","minimum":0,"maximum":100000000},"castShadows":{"type":"boolean"},
          "attenuationRadius":{"type":"number","minimum":1,"maximum":10000000},"outerCone":{"type":"number","minimum":1,"maximum":89}
        }},
        "parameter":{"type":"object","required":["name","type"],"additionalProperties":false,"properties":{
          "name":{"$ref":"#/$defs/id"},"type":{"type":"string","enum":["scalar","vector","texture"]},
          "scalar":{"type":"number","minimum":-100000000,"maximum":100000000},"vector":{"$ref":"#/$defs/v3"},"texture":{"$ref":"#/$defs/id"}
        }},
        "reference":{"type":"string","maxLength":64,"pattern":"^(parameter:[A-Za-z][A-Za-z0-9_]{0,47}|function:[A-Za-z][A-Za-z0-9_]{0,47}|uv0|worldPosition|pixelNormal|cameraVector)$"},
        "function":{"type":"object","required":["id","code","inputs","output"],"additionalProperties":false,"properties":{
          "id":{"$ref":"#/$defs/id"},"code":{"type":"string","maxLength":12000,"description":"HLSL body for an editable UE Custom expression."},
          "output":{"type":"string","enum":["float","float2","float3","float4"]},
          "inputs":{"type":"array","maxItems":16,"items":{"type":"object","required":["name","type","from"],"additionalProperties":false,"properties":{
            "name":{"$ref":"#/$defs/id"},"type":{"type":"string","enum":["float","float2","float3","float4","texture2d"]},"from":{"$ref":"#/$defs/reference"}
          }}}
        }},
        "material":{"type":"object","required":["id","shading","pins"],"additionalProperties":false,"properties":{
          "id":{"$ref":"#/$defs/id"},"shading":{"type":"string","enum":["default-lit","unlit"]},
          "twoSided":{"type":"boolean"},
          "parameters":{"type":"array","maxItems":32,"items":{"$ref":"#/$defs/parameter"}},
          "functions":{"type":"array","maxItems":16,"items":{"$ref":"#/$defs/function"}},
          "pins":{"type":"object","additionalProperties":false,"properties":{
            "baseColor":{"$ref":"#/$defs/reference"},"metallic":{"$ref":"#/$defs/reference"},"specular":{"$ref":"#/$defs/reference"},
            "roughness":{"$ref":"#/$defs/reference"},"normal":{"$ref":"#/$defs/reference"},"emissive":{"$ref":"#/$defs/reference"},
            "ambientOcclusion":{"$ref":"#/$defs/reference"}
          }}
        }}
      }
    }
    """)!.AsObject();

    internal static void Validate(JsonObject recipe)
    {
        var schema = Describe();
        ValidateValue(recipe, schema, "recipe");
        var textures = Unique(Items(recipe, "textures"), "id");
        var materials = Unique(Items(recipe, "materials"), "id");
        Unique(Items(recipe, "meshes"), "id");
        Unique(Items(recipe, "lights"), "id");
        foreach (var mesh in Items(recipe, "meshes"))
        {
            if (!materials.Contains(mesh["material"]!.ToString()))
                throw new ArgumentException("网格引用了未声明的材质。");
            if (mesh["scale"] is JsonArray scale && scale.Any(axis => axis!.GetValue<double>() == 0))
                throw new ArgumentException("网格缩放各轴必须为非零值。");
        }

        foreach (var material in Items(recipe, "materials"))
        {
            var items = Items(material, "parameters").ToArray();
            Unique(items, "name");
            var sources = new HashSet<string>(["uv0", "worldPosition", "pixelNormal", "cameraVector"], StringComparer.Ordinal);
            foreach (var parameter in items)
            {
                string type = parameter["type"]!.ToString();
                if (parameter[type] == null || new[] { "scalar", "vector", "texture" }.Count(parameter.ContainsKey) != 1)
                    throw new ArgumentException("材质参数需要一个与类型匹配的值。");
                if (type == "texture" && !textures.Contains(parameter[type]!.ToString()))
                    throw new ArgumentException("材质参数引用了未声明的纹理。");
                sources.Add("parameter:" + parameter["name"]);
            }

            var functions = Items(material, "functions").ToArray();
            Unique(functions, "id");
            foreach (var function in functions)
            {
                var inputs = Items(function, "inputs").ToArray();
                Unique(inputs, "name");
                foreach (var input in inputs)
                    if (!sources.Contains(input["from"]!.ToString()))
                        throw new ArgumentException("材质函数只能引用已声明参数、在前的函数或内置输入。");
                sources.Add("function:" + function["id"]);
            }

            var pins = material["pins"]!.AsObject();
            if (pins.Count == 0 || pins.Any(pin => !sources.Contains(pin.Value!.ToString())) ||
                material["shading"]!.ToString() == "unlit" && !pins.ContainsKey("emissive"))
                throw new ArgumentException("材质需要连接有效的输出；Unlit 需要 Emissive。");
        }

        void ValidateValue(JsonNode? value, JsonObject rules, string path)
        {
            if (rules["$ref"] is JsonValue reference)
                rules = schema["$defs"]![reference.ToString().Split('/')[^1]]!.AsObject();
            string type = rules["type"]!.ToString();
            if (type == "object" && value is JsonObject obj)
            {
                var properties = rules["properties"]!.AsObject();
                if (rules["required"] is JsonArray required && required.Any(key => !obj.ContainsKey(key!.ToString())))
                    throw new ArgumentException($"{path} 缺少必要字段。");
                foreach (var property in obj)
                    if (properties[property.Key] is JsonObject nested)
                        ValidateValue(property.Value, nested, path + "." + property.Key);
                    else throw new ArgumentException($"{path} 包含未知字段 {property.Key}。");
                return;
            }
            if (type == "array" && value is JsonArray array)
            {
                if (array.Count < (rules["minItems"]?.GetValue<int>() ?? 0) || array.Count > rules["maxItems"]!.GetValue<int>() ||
                    rules["uniqueItems"]?.GetValue<bool>() == true && array.Select(node => node?.ToJsonString()).Distinct().Count() != array.Count)
                    throw new ArgumentException($"{path} 的项目数量或内容无效。");
                for (int index = 0; index < array.Count; index++)
                    ValidateValue(array[index], rules["items"]!.AsObject(), $"{path}[{index}]");
                return;
            }
            if (value is JsonValue scalar)
            {
                if (type == "boolean" && scalar.TryGetValue<bool>(out _)) return;
                if (type is "integer" or "number" && double.TryParse(scalar.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) &&
                    double.IsFinite(number) && (type != "integer" || number == Math.Truncate(number)) &&
                    number >= rules["minimum"]!.GetValue<double>() && number <= rules["maximum"]!.GetValue<double>()) return;
                if (type == "string" && scalar.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) &&
                    text.Length <= (rules["maxLength"]?.GetValue<int>() ?? 128) &&
                    (rules["enum"] is not JsonArray allowed || allowed.Any(node => node!.ToString() == text)) &&
                    (rules["pattern"] == null || Regex.IsMatch(text, rules["pattern"]!.ToString(), RegexOptions.CultureInvariant))) return;
            }
            throw new ArgumentException($"{path} 的类型或值无效。");
        }
    }

    internal static IEnumerable<JsonObject> Items(JsonObject obj, string key) =>
        obj[key] is JsonArray array ? array.Cast<JsonObject>() : [];

    private static HashSet<string> Unique(IEnumerable<JsonObject> values, string field)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
            if (!keys.Add(value[field]!.ToString()))
                throw new ArgumentException($"还原配方中的 {field} 重复。");
        return keys;
    }
}
