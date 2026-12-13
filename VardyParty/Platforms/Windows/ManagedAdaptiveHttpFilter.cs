using System.Runtime.InteropServices.WindowsRuntime;
using VardyParty.Playback;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.Web.Http.Filters;
using WebHttpRequestMessage = Windows.Web.Http.HttpRequestMessage;
using WebHttpResponseMessage = Windows.Web.Http.HttpResponseMessage;
using WebHttpStreamContent = Windows.Web.Http.HttpStreamContent;
using WebHttpProgress = Windows.Web.Http.HttpProgress;
using WebHttpStatusCode = Windows.Web.Http.HttpStatusCode;

namespace VardyParty.Platforms.Windows
{
    /// <summary>
    /// Hands every request <c>AdaptiveMediaSource</c> makes while it builds a source (the variant and
    /// audio playlists of a master) to <see cref="ManagedPlaylistFetcher"/>, so none of them uses
    /// WinRT networking. A thin type conversion: what to fetch, how, and what to log is decided in Core.
    /// </summary>
    internal sealed class ManagedAdaptiveHttpFilter(ManagedPlaylistFetcher fetcher) : IHttpFilter
    {
        public IAsyncOperationWithProgress<WebHttpResponseMessage, WebHttpProgress> SendRequestAsync(WebHttpRequestMessage request)
            => AsyncInfo.Run<WebHttpResponseMessage, WebHttpProgress>(async (cancellationToken, _) =>
            {
                var headers = request.Headers
                    .Select(h => new KeyValuePair<string, string>(h.Key, h.Value))
                    .ToList();
                var answer = await fetcher
                    .SendAsync(new ManagedFetchRequest(request.Method.Method, request.RequestUri, headers), cancellationToken)
                    .ConfigureAwait(false);

                var response = new WebHttpResponseMessage((WebHttpStatusCode)answer.Status);
                var stream = new InMemoryRandomAccessStream();
                using (var writer = new DataWriter(stream))
                {
                    writer.WriteBytes(answer.Body);
                    await writer.StoreAsync();
                    writer.DetachStream();
                }

                stream.Seek(0);
                response.Content = new WebHttpStreamContent(stream);
                if (!string.IsNullOrEmpty(answer.ContentType))
                    response.Content.Headers.TryAppendWithoutValidation("Content-Type", answer.ContentType);
                return response;
            });

        public void Dispose()
        {
        }
    }
}
