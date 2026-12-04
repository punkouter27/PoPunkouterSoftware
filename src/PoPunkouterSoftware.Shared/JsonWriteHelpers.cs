using System.Text;
using System.Text.Json;

namespace PoPunkouterSoftware.Shared;

/// <summary>
/// Trim-safe, zero-reflection JSON serialization helpers built on <see cref="Utf8JsonWriter"/>
/// for browser/WASM interop payloads that hold dynamic dictionary maps.
/// </summary>
public static class JsonWriteHelpers
{
    public static string SerializeNestedJsonMap(IReadOnlyDictionary<string, Dictionary<string, JsonElement>> map)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var (name, spec) in map)
            {
                w.WritePropertyName(name);
                w.WriteStartObject();
                foreach (var (k, v) in spec)
                {
                    w.WritePropertyName(k);
                    v.WriteTo(w);
                }
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    public static string SerializeBoolMap(IReadOnlyDictionary<string, bool> map)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            foreach (var (k, v) in map)
                w.WriteBoolean(k, v);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }
}
