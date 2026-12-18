#if MACOS
using AVFoundation;
using Alcifra.Messenger.Client.Display;
using Foundation;

namespace Alcifra.DesktopClient.Services;

/// <summary>
/// Answers the system player's requests for an asset from its bytes (#2036), held in memory or read from storage a range at
/// a time (<see cref="IMediaBytes"/>): what it is (its uniform type, its length, that any range may be asked for) and each
/// range it asks, a seek's and a "to the end" alike, cut into bounded answers by <see cref="MemoryRanges"/>. A request the
/// player gives up (it seeked elsewhere) stops being answered, and so stops being fetched. The phone's loader, line for
/// line (Messenger.Views, Mobile ADR 0030): the arithmetic is the Messenger's and shared; the delegate is this few lines on
/// each platform.
/// </summary>
internal sealed class MemoryAssetLoader(IMediaBytes content, string identifier) : AVAssetResourceLoaderDelegate
{
    /// <summary>Any address of a scheme the system does not know sends every request to the loader; the name says what it is.</summary>
    public static readonly NSUrl Address = new("alcifra-memory://player/content");

    // A RANGE-BACKED source is paced, unlike bytes already in memory (#2316): AVPlayer asks a "to the end" request and
    // cancels it once it has buffered enough, so answering the chunks as fast as they decode made it pull ~19-35 MB of a
    // 59 MB video before the first frame. A bounded rate (~10 MiB/s, far above any played bitrate) lets the player stop
    // the request after its own buffer target — measured on the 64 MiB spike: ~6-9 MB fetched instead of ~40 MB, with
    // first progress within ~0.4 s. Slower storage is not slowed further: the allowance is wall-clock since the request
    // began, so a fetch that already took longer than its pace waits nothing.
    private const long PacedBytesPerSecond = 10L * 1024 * 1024;
    private readonly CancellationTokenSource _stop = new();

    public override bool ShouldWaitForLoadingOfRequestedResource(AVAssetResourceLoader resourceLoader, AVAssetResourceLoadingRequest loadingRequest)
    {
        DesktopLog.Debug("Memory player: asked for {Offset}+{Length} (to the end: {ToEnd}, information: {Information})",
            loadingRequest.DataRequest?.RequestedOffset, loadingRequest.DataRequest?.RequestedLength,
            loadingRequest.DataRequest?.RequestsAllDataToEndOfResource, loadingRequest.ContentInformationRequest is not null);
        if (loadingRequest.ContentInformationRequest is { } information)
        {
            information.ContentType = identifier;
            information.ContentLength = content.Length;
            information.ByteRangeAccessSupported = true;
        }

        if (loadingRequest.DataRequest is not { } data)
        {
            loadingRequest.FinishLoading();
            return true;
        }

        // Answered off the loader's queue, so a long "to the end" does not hold up the next request (a seek) behind it.
        var (offset, length, current, toEnd) = (data.RequestedOffset, (long)data.RequestedLength, data.CurrentOffset, data.RequestsAllDataToEndOfResource);
        var stop = _stop.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                var paced = content is not MemoryMediaBytes;
                var started = System.Diagnostics.Stopwatch.StartNew();
                long pacedBytes = 0;
                foreach (var range in MemoryRanges.Answer(content.Length, offset, length, current, toEnd))
                {
                    if (loadingRequest.IsCancelled)
                    {
                        return;
                    }

                    var bytes = await content.ReadAsync(range.Offset, range.Length, stop).ConfigureAwait(false);
                    if (loadingRequest.IsCancelled)
                    {
                        return;
                    }

                    data.Respond(NSData.FromArray(bytes));
                    if (paced)
                    {
                        pacedBytes += bytes.Length;
                        var dueMs = pacedBytes * 1000 / PacedBytesPerSecond;
                        var remaining = dueMs - started.ElapsedMilliseconds;
                        if (remaining > 0)
                        {
                            await Task.Delay((int)remaining, stop).ConfigureAwait(false);
                        }
                    }
                }

                if (!loadingRequest.IsCancelled)
                {
                    loadingRequest.FinishLoading();
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The player or the view went away: nothing to report or finish.
            }
            catch (Exception e) when ((e is HttpRequestException or TaskCanceledException or IOException) && !stop.IsCancellationRequested)
            {
                // A range storage did not answer: the player shows its own failure, and the next seek asks again.
                DesktopLog.Warn("Memory player: a range could not be read: {Reason}", e.Message);
                loadingRequest.FinishLoadingWithError(new NSError(NSError.CocoaErrorDomain, (nint)NSCocoaError.FileReadUnknown));
            }
        });
        return true;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop.Cancel();
        }

        base.Dispose(disposing);
    }
}
#endif
