namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// One request to the service's API, independent of the web server underneath: method and path (upper and lower case,
/// no trailing slash), the query, the body as text, and the answer a handler gives (status and JSON bytes).
/// </summary>
public sealed class ApiCall(string method, string path, IReadOnlyDictionary<string, string> query, string body)
{
    public string Method { get; } = method.ToUpperInvariant();

    public string Path { get; } = path.TrimEnd('/').ToLowerInvariant();

    public string Body { get; } = body;

    /// <summary>The body as sent, for file uploads (an image, a .docx); empty where the host passes text only.</summary>
    public byte[] RawBody { get; init; } = [];

    /// <summary>Extra response headers a handler sets (the editor's print warnings).</summary>
    public Dictionary<string, string> ResponseHeaders { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void Header(string name, string value) => ResponseHeaders[name] = value;

    /// <summary>The signed-in user (Azure web host); null for the local dashboard.</summary>
    public string? User { get; set; }

    /// <summary>The app roles of the signed-in Entra user; null when the host has no Entra sign-in (the editor's local mode).</summary>
    public IReadOnlyCollection<string>? Roles { get; set; }

    /// <summary>The caller as <see cref="P2Plus.CompanyAccess"/> names a person; null when the host does not know who it is.</summary>
    public string? Person { get; set; }

    /// <summary>The companies the caller sees, set before a route answers; null on a host without companies: everything.</summary>
    internal P2Plus.CompanyScope? Scope { get; set; }

    public int Status { get; private set; } = 200;

    public byte[] Answer { get; private set; } = Array.Empty<byte>();

    public string? Query(string name) => query.TryGetValue(name, out var value) ? value : null;

    /// <summary>Null for JSON; set for a file answer (a PDF or an XML), with the name it downloads under.</summary>
    public string? ContentType { get; private set; }

    public string? FileName { get; private set; }

    /// <summary>True: the file opens in the browser (a PDF preview); false: it downloads.</summary>
    public bool Inline { get; private set; }

    public void Respond(int status, byte[] answer)
    {
        Status = status;
        Answer = answer;
    }

    public void RespondFile(byte[] content, string contentType, string fileName, bool inline)
    {
        Status = 200;
        Answer = content;
        ContentType = contentType;
        FileName = fileName;
        Inline = inline;
    }
}