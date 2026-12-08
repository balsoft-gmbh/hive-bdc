namespace Balsoft.Hive.BDC.Connectors;

/// <summary>
/// The connector kinds this version knows, by name: targets an outbound flow delivers to and sources an inbound flow
/// reads from. A new DMS is one class and one line here; the processors, the settings and the ledger do not change.
/// </summary>
public sealed class ConnectorRegistry
{
    private readonly Dictionary<string, Func<TargetRuntime, IDocumentTarget>> _targets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<SourceRuntime, IRecordSource>> _sources = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _sourceOrder = new();
    private readonly Dictionary<string, Func<SourceRuntime, IDestinationKind>> _destinations = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _destinationOrder = new();
    private readonly Dictionary<string, Func<IConnectionKind>> _connectionKinds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _connectionOrder = new();

    public static ConnectorRegistry BuiltIn()
    {
        var registry = new ConnectorRegistry();
        registry.RegisterTarget(TargetKinds.SharePoint, runtime => new SharePointDocumentTarget(runtime.Uploader));
        registry.RegisterTarget(TargetKinds.Mail, runtime => new MailDocumentTarget(runtime.Options.Mail, runtime.Mailer));
        registry.RegisterTarget(ConnectionKinds.DocuWare, runtime => new DocuWareDocumentTarget(runtime.Options, DocuWareClients.For));
        registry.RegisterTarget("blob", runtime => new BlobDocumentTarget(runtime.Options, (c, container) => AzureBlobStore.For(c, container)));
        registry.RegisterTarget(ConnectionKinds.Https, runtime => new HttpsDocumentTarget(runtime.Options));
        registry.RegisterTarget(ConnectionKinds.ServiceBus, runtime => new ServiceBusDocumentTarget(runtime.Options));
        registry.RegisterSource(ConnectionKinds.DocuWare, runtime => new DocuWareRecordSource(runtime, DocuWareClients.For));
        registry.RegisterSource(TargetKinds.SharePoint, runtime => new SharePointRecordSource(runtime.SharePointAuth));
        registry.RegisterDestination(TargetKinds.SharePoint, runtime => new SharePointDestinationKind(runtime));
        registry.RegisterDestination(ConnectionKinds.DocuWare, runtime => new DocuWareDestinationKind(runtime, DocuWareClients.For));
        registry.RegisterDestination("blob", runtime => new BlobDestinationKind(runtime));
        registry.RegisterDestination(ConnectionKinds.Https, runtime => new HttpsDestinationKind(runtime));
        registry.RegisterDestination(ConnectionKinds.ServiceBus, runtime => new ServiceBusDestinationKind(runtime));
        registry.RegisterConnectionKind(ConnectionKinds.DocuWare, () => new DocuWareConnectionKind());
        registry.RegisterConnectionKind(ConnectionKinds.AzureStorage, () => new AzureStorageConnectionKind());
        registry.RegisterConnectionKind(ConnectionKinds.Https, () => new HttpsConnectionKind());
        registry.RegisterConnectionKind(ConnectionKinds.ServiceBus, () => new ServiceBusConnectionKind());
        registry.RegisterConnectionKind(ConnectionKinds.SqlServer, () => new Balsoft.Hive.BDC.P2Plus.SqlServerConnectionKind());
        registry.RegisterInbound("folder", _ => new FolderInboundTarget());
        registry.RegisterInbound("blob", options => new BlobInboundTarget(options, (c, container) => AzureBlobStore.For(c, container)));
        registry.RegisterInbound(ConnectionKinds.ServiceBus,
            options => new ServiceBusInboundTarget(options, AzureServiceBus.Outbox, (c, container) => AzureBlobStore.For(c, container)));
        return registry;
    }

    private readonly Dictionary<string, Func<BDCOptions, IInboundTarget>> _inbound = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _inboundOrder = new();

    /// <summary>A place an inbound flow delivers its CSV to (where the ERP reads).</summary>
    public void RegisterInbound(string kind, Func<BDCOptions, IInboundTarget> create)
    {
        string key = TargetKinds.Clean(kind);
        if (!_inbound.ContainsKey(key)) _inboundOrder.Add(key);
        _inbound[key] = create;
    }

    /// <summary>The inbound destination kinds in the order they were registered (the order of the choices in the dashboard).</summary>
    public IReadOnlyList<string> InboundKindNames => _inboundOrder;

    /// <summary>The inbound destination for <paramref name="kind"/>, or null when this version does not know the kind.</summary>
    public IInboundTarget? Inbound(string kind, BDCOptions options)
        => _inbound.TryGetValue(TargetKinds.Clean(kind), out var create) ? create(options) : null;

    /// <summary>The Settings side of a destination kind (its page and lists); delivery is the target of the same kind.</summary>
    public void RegisterDestination(string kind, Func<SourceRuntime, IDestinationKind> create)
    {
        string key = TargetKinds.Clean(kind);
        if (!_destinations.ContainsKey(key)) _destinationOrder.Add(key);
        _destinations[key] = create;
    }

    public IReadOnlyList<string> DestinationKindNames => _destinationOrder;

    public IDestinationKind? Destination(string kind, SourceRuntime runtime)
        => _destinations.TryGetValue(TargetKinds.Clean(kind), out var create) ? create(runtime) : null;

    public void RegisterConnectionKind(string kind, Func<IConnectionKind> create)
    {
        string key = TargetKinds.Clean(kind);
        if (!_connectionKinds.ContainsKey(key)) _connectionOrder.Add(key);
        _connectionKinds[key] = create;
    }

    public IReadOnlyList<string> ConnectionKindNames => _connectionOrder;

    public IConnectionKind? ConnectionKind(string kind)
        => _connectionKinds.TryGetValue(TargetKinds.Clean(kind), out var create) ? create() : null;

    public void RegisterSource(string kind, Func<SourceRuntime, IRecordSource> create)
    {
        string key = TargetKinds.Clean(kind);
        if (!_sources.ContainsKey(key)) _sourceOrder.Add(key);
        _sources[key] = create;
    }

    /// <summary>The source kinds in the order they were registered (the order of the tiles in the dashboard).</summary>
    public IReadOnlyList<string> SourceKindNames => _sourceOrder;

    /// <summary>The source for <paramref name="kind"/>, or null when this version does not know the kind.</summary>
    public IRecordSource? Source(string kind, SourceRuntime runtime)
        => _sources.TryGetValue(TargetKinds.Clean(kind), out var create) ? create(runtime) : null;

    public void RegisterTarget(string kind, Func<TargetRuntime, IDocumentTarget> create)
        => _targets[TargetKinds.Clean(kind)] = create;

    public IReadOnlyCollection<string> TargetKindNames => _targets.Keys;

    /// <summary>The target for <paramref name="kind"/>, or null when this version does not know the kind.</summary>
    public IDocumentTarget? Target(string kind, TargetRuntime runtime)
        => _targets.TryGetValue(TargetKinds.Clean(kind), out var create) ? create(runtime) : null;
}

/// <summary>One DocuWare client per connection and its sign-in data, so a token and the cabinet fields are reused across documents.</summary>
public static class DocuWareClients
{
    private static readonly Dictionary<string, DocuWareClient> Cache = new(StringComparer.Ordinal);
    private static readonly object Gate = new();

    public static DocuWareClient For(ConnectionOptions connection)
    {
        string password = SecretProtector.Unprotect(connection.Secret);
        string key = string.Join("|", connection.Id, connection.Setting("Url"), connection.Setting("UserName"),
            Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(password))));
        lock (Gate)
        {
            if (!Cache.TryGetValue(key, out var client))
                Cache[key] = client = new DocuWareClient(connection.Setting("Url"), connection.Setting("UserName"), password);
            return client;
        }
    }
}