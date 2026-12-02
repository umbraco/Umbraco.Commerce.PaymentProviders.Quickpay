using Flurl.Http;

namespace Umbraco.Commerce.PaymentProviders.Quickpay.UnitTests
{
    // Makes sure no spec in this project can reach a real host. HttpTest answers the specs that use it;
    // any Flurl client created outside HttpTest gets this handler, which never forwards the request.
    internal static class NoNetworkGuard
    {
        // A spec can set this to run code as each request reaches the guard, e.g. to cancel a token between two calls.
        internal static readonly AsyncLocal<Action<HttpRequestMessage>?> BeforeSend = new();

#pragma warning disable CA2255 // ModuleInitializer is the only way to install the guard before any spec runs
        [System.Runtime.CompilerServices.ModuleInitializer]
#pragma warning restore CA2255
        internal static void Install() => FlurlHttp.Clients.WithDefaults(b => b.AddMiddleware(() => new Handler()));

        private sealed class Handler : DelegatingHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                BeforeSend.Value?.Invoke(request);
                cancellationToken.ThrowIfCancellationRequested();
                throw new InvalidOperationException($"A spec tried to call {request.RequestUri} outside Flurl's HttpTest");
            }
        }
    }
}
