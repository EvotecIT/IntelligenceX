using System.Net.Http.Json;
using System.Net.Sockets;

namespace IntelligenceX.Ledger.Contracts;

/// <summary>Tries alternate addresses of one pinned writer only before an HTTP request could have been sent.</summary>
internal sealed class LedgerRouteHandler(Uri primary, Uri[] alternate, HttpMessageHandler transport) : DelegatingHandler(transport) {
    private readonly Uri[] _routes = [primary, .. alternate];
    private int _preferred;

    // Distinguish an error from the connect callback from an error on an established connection.
    internal sealed class ConnectFailure(SocketError code) : SocketException((int)code);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) {
        var original = request.RequestUri;
        if (original is null || !primary.IsBaseOf(original) || request.Content is not (null or ByteArrayContent or JsonContent))
            return await base.SendAsync(request, token).ConfigureAwait(false);

        var preferred = Volatile.Read(ref _preferred);
        for (var attempt = 0; ; attempt++) {
            var index = (preferred + attempt) % _routes.Length;
            var address = new UriBuilder(_routes[index]) { Path = original.AbsolutePath, Query = original.Query }.Uri;
            using var candidate = new HttpRequestMessage(request.Method, address) {
                Content = request.Content, Version = request.Version, VersionPolicy = request.VersionPolicy
            };
            foreach (var header in request.Headers)
                candidate.Headers.TryAddWithoutValidation(header.Key, header.Value);
            foreach (var option in request.Options)
                candidate.Options.Set(new HttpRequestOptionsKey<object?>(option.Key), option.Value);
            try {
                var response = await base.SendAsync(candidate, token).ConfigureAwait(false);
                Volatile.Write(ref _preferred, index);
                return response;
            } catch (HttpRequestException error) when (!token.IsCancellationRequested && attempt + 1 < _routes.Length &&
                (error.HttpRequestError is HttpRequestError.NameResolutionError or HttpRequestError.SecureConnectionError ||
                    error.InnerException is ConnectFailure)) {
                // A failed DNS lookup, connection attempt or TLS handshake has sent no command. A timeout after
                // connecting, a dropped response, and all HTTP statuses keep the original attempt's disposition.
            } catch (OperationCanceledException error) when (!token.IsCancellationRequested && error.InnerException is TimeoutException) {
                // Inside HttpClient's handler, this shape is SocketsHttpHandler's own connection setup timeout.
                // Cancellation of the whole request has cancelled token and skips this catch.
                if (attempt + 1 == _routes.Length)
                    throw new HttpRequestException(HttpRequestError.ConnectionError, "Ledger connection setup timed out.",
                        new ConnectFailure(SocketError.TimedOut));
            } finally {
                // The caller owns the repeatable content. A failed connection has not started writing it.
                candidate.Content = null;
            }
        }
    }
}
