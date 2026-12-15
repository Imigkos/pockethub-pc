using System.Xml;
using System.Xml.Linq;

namespace PocketHub.Pc;

/// <summary>The parts of Apollo's GameStream /serverinfo answer the app uses.</summary>
public sealed record ServerInfo(string HostName, string AppVersion, string UniqueId)
{
    /// <summary>
    /// Parses /serverinfo XML. Same rule as the handheld: root status 200, a streaming version and a host id.
    /// Returns null for anything else.
    /// </summary>
    public static ServerInfo? Parse(string xml)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(xml, LoadOptions.None);
        }
        catch (XmlException)
        {
            return null;
        }

        var root = doc.Root;
        if (root is null || root.Name.LocalName != "root") return null;
        if ((string?)root.Attribute("status_code") != "200") return null;

        var version = root.Element("appversion")?.Value.Trim() ?? "";
        var id = root.Element("uniqueid")?.Value.Trim() ?? "";
        if (version.Length == 0 || id.Length == 0) return null;
        return new ServerInfo(root.Element("hostname")?.Value.Trim() ?? "", version, id);
    }
}

/// <summary>Reads /serverinfo over plain HTTP on loopback, where Apollo answers without pairing.</summary>
public sealed class HttpApolloProbe : IApolloProbe
{
    private readonly HttpClient _http;
    private readonly Func<string> _url;

    public HttpApolloProbe(HttpClient http, Func<string> url)
    {
        _http = http;
        _url = url;
    }

    public async Task<ServerInfo?> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = await _http.GetAsync(_url(), timeout.Token);
            if (!response.IsSuccessStatusCode) return null;
            return ServerInfo.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (Exception e) when ((e is HttpRequestException or OperationCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
