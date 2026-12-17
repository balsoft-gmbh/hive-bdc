using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace Balsoft.Hive.BDC.App.Services;

/// <summary>
/// The Entra sign-in of the Users and roles page. The service runs the PKCE flow of the console (EditorSignIn) with the
/// app registration of the Web console page; the answer comes back to a listener of this app on localhost, which Entra
/// accepts on any port for the registered http://localhost/signin. The browser shows the Microsoft sign-in.
/// </summary>
public static class DashboardSignIn
{
    public sealed record Result(string? Session, string Name, string Problem);

    public static async Task<Result> RunAsync(LoopbackClient client, CancellationToken ct)
    {
        int port = FreePort();
        string redirect = $"http://localhost:{port}/signin";
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        var start = await client.CallAsync(HttpMethod.Post, "/dashboard/sign-in/start", new { redirectUri = redirect }, ct: ct);
        if (!start.Ok || (string?)start.Body?["url"] is not { Length: > 0 } url) return new Result(null, "", start.Message);
        if (!Uri.TryCreate(url, UriKind.Absolute, out var page) || page.Scheme != Uri.UriSchemeHttps) return new Result(null, "", "The service named no Microsoft sign-in page.");
        Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(TimeSpan.FromMinutes(5));
        HttpListenerContext context;
        try
        {
            while (true)
            {
                context = await listener.GetContextAsync().WaitAsync(wait.Token);
                if (context.Request.Url?.AbsolutePath == "/signin") break;
                context.Response.StatusCode = 404;
                context.Response.Close();
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new Result(null, "", "No answer from the sign-in within 5 minutes. Try again.");
        }

        var answer = SignInAnswer.Parse(context.Request.Url!.Query);
        byte[] closeTab = Encoding.UTF8.GetBytes("<!DOCTYPE html><html lang=\"en\"><meta charset=\"utf-8\"><title>Hive BDC</title>"
            + "<body style=\"font-family:Segoe UI,sans-serif;margin:40px\"><p>You can close this tab and go back to the Hive BDC dashboard.</p></body></html>");
        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.OutputStream.WriteAsync(closeTab, ct);
        context.Response.Close();

        var complete = await client.CallAsync(HttpMethod.Post, "/dashboard/sign-in/complete",
            new { state = answer.State, code = answer.Code, error = answer.Error, errorDescription = answer.ErrorDescription, redirectUri = redirect }, ct: ct);
        return complete.Ok && (string?)complete.Body?["session"] is { Length: > 0 } session
            ? new Result(session, (string?)complete.Body?["name"] ?? "", "")
            : new Result(null, "", complete.Message);
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}