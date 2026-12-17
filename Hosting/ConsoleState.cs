namespace Balsoft.Hive.BDC.Hosting;

/// <summary>
/// What became of the web console at this start, for GET /status: off, listening under its address, or the reason it is not
/// there. The console host writes it, the loopback API reads it.
/// </summary>
public sealed class ConsoleState
{
    private volatile Snapshot _now = new("off", "", "");

    public sealed record Snapshot(string State, string Url, string Problem);

    public Snapshot Now => _now;

    public void Starting() => _now = new("starting", "", "");

    public void Listening(string url, string problem = "") => _now = new("listening", url, problem);

    public void Failed(string problem) => _now = new("failed", "", problem);
}