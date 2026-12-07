using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TheConnectorApp.Modules.Ipc;

/// <summary>
/// Single shared <see cref="JsonSerializerOptions"/> instance for the custom FileZilla
/// IPC wire format. Don't create per-call options — System.Text.Json caches metadata
/// against the options instance and throws away the cache if a new one is passed.
/// </summary>
/// <remarks>
/// Wire format decisions, matched to the C++ side (src/engine/connector):
/// <list type="bullet">
/// <item>snake_case field names — declared explicitly via <c>[JsonPropertyName]</c> on
///       every DTO, so no global naming policy is needed and we never accidentally
///       rewrite a field that must stay snake_case.</item>
/// <item><c>WriteIndented = false</c> — compact JSON, one object per pipe frame.</item>
/// <item><c>WhenWritingNull</c> — optional fields (e.g. <c>error</c>) are omitted when
///       null. The C++ side uses <c>json.value("error", "")</c> semantics so a missing
///       key is treated as empty.</item>
/// <item><c>UnsafeRelaxedJsonEscaping</c> — allows non-ASCII characters (filenames,
///       paths) to pass through unescaped. The stream is UTF-8 end-to-end; HTML-safe
///       escaping is pointless and would bloat paths.</item>
/// <item><c>PropertyNameCaseInsensitive = false</c> — the C++ side emits exact
///       snake_case; accepting case variants would just hide bugs.</item>
/// </list>
/// </remarks>
internal static class IpcJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = false,
        DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented               = false,
        Encoder                     = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}
