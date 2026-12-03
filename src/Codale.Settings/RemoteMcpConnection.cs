using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

using Codale.Core.Processes;

using ModelContextProtocol.Authentication;
using ModelContextProtocol.Client;

namespace Codale.Settings;

public static class RemoteMcpConnection
{
    private static string TokenKey(Guid connection) => $"agent.extensions.mcp.oauth.{connection:N}";

    internal static void ClearLogin(ApplicationDatabase database, Guid connection) =>
        database.SetSetting(TokenKey(connection), "");

    public static HttpClientTransport CreateTransport(AgentMcpServer server, ApplicationDatabase database,
        Uri? redirect = null, Func<AuthorizationCallbackContext, CancellationToken, Task<AuthorizationResult?>>? authorize = null)
    {
        var connection = server.OAuthConnection ?? throw new InvalidOperationException("Browser sign-in is disabled.");
        return new HttpClientTransport(new HttpClientTransportOptions
        {
            Name = server.Name,
            Endpoint = new Uri(server.Url!),
            TransportMode = HttpTransportMode.StreamableHttp,
            OAuth = new ClientOAuthOptions
            {
                RedirectUri = redirect ?? new Uri("http://127.0.0.1/"),
                DynamicClientRegistration = new() { ClientName = "Codale" },
                TokenCache = new TokenCache(database, connection),
                AuthorizationCallbackHandler = authorize ?? ((_, _) =>
                    throw new InvalidOperationException("Sign in again from Settings → Extensions.")),
            },
        });
    }

    internal static async Task ConnectAsync(AgentMcpServer server, ApplicationDatabase database, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));

        // Ask Windows for a free port, then reserve the callback for the duration of sign-in.
        var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();

        using var listener = new HttpListener();
        var origin = $"http://127.0.0.1:{port}/";
        listener.Prefixes.Add(origin);
        listener.Start();
        await using var transport = CreateTransport(server, database, new Uri(origin + "callback"),
            (context, ct) => AuthorizeAsync(listener, context, ct));
        await using var client = await McpClient.CreateAsync(transport, cancellationToken: timeout.Token).ConfigureAwait(false);
    }

    private static async Task<AuthorizationResult?> AuthorizeAsync(HttpListener listener, AuthorizationCallbackContext context,
        CancellationToken cancellationToken)
    {
        if (context.AuthorizationUri.Scheme != "https" && !context.AuthorizationUri.IsLoopback)
            throw new InvalidDataException("The sign-in page must use HTTPS.");

        using var browser = await ProcessUtil.StartAsync(new ProcessStartInfo(context.AuthorizationUri.AbsoluteUri)
        {
            UseShellExecute = true,
        }).ConfigureAwait(false);

        var expectedState = System.Web.HttpUtility.ParseQueryString(context.AuthorizationUri.Query)["state"];
        while (true)
        {
            var callback = await listener.GetContextAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
            var query = callback.Request.QueryString;
            var matches = callback.Request.HttpMethod == "GET" && callback.Request.Url?.AbsolutePath == context.RedirectUri.AbsolutePath &&
                expectedState is not null && query["state"] == expectedState;
            var code = query["code"];
            var reply = matches
                ? code is null ? "Sign-in was declined. Return to Codale to try again." : "Sign-in response received. Return to Codale."
                : "This is not the active Codale sign-in request.";
            using (var response = callback.Response)
            {
                response.StatusCode = matches ? 200 : 400;
                response.ContentType = "text/plain; charset=utf-8";
                response.Headers["Cache-Control"] = "no-store";
                var bytes = Encoding.UTF8.GetBytes(reply);
                response.ContentLength64 = bytes.Length;
                await response.OutputStream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            }

            if (matches)
                return new AuthorizationResult { Code = code, State = query["state"], Iss = query["iss"] };
        }
    }

    private sealed class TokenCache(ApplicationDatabase database, Guid connection) : ITokenCache
    {
        public ValueTask<TokenContainer?> GetTokensAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var json = SecretProtector.Unprotect(database.GetSetting(TokenKey(connection)) ?? "");
            return ValueTask.FromResult(json.Length == 0 ? null : JsonSerializer.Deserialize<TokenContainer>(json));
        }

        public ValueTask StoreTokensAsync(TokenContainer tokens, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var stored = SecretProtector.Protect(JsonSerializer.Serialize(tokens));
            // A refresh from an existing session must not restore a removed login.
            database.UpdateSetting(TokenKey(connection), current => current == "" ? "" : stored);
            return ValueTask.CompletedTask;
        }
    }
}
