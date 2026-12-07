#if !HAS_UNO
using System;
using System.Threading;
using System.Threading.Tasks;

namespace WinDouYin.Controls;

/// <summary>
/// Headless B2-Lite analyzer for host-side crop precomputation. It runs the
/// existing NVDEC shadow worker only; it never opens a visible player or a
/// second playback pipeline.
/// </summary>
public sealed class B2LiteCropAnalyzer : ICropAnalyzer
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);
    private static readonly B2LiteShadowWorker PersistentWorker = B2LiteShadowWorker.Shared;

    public async Task<CropRegion?> AnalyzeAsync(
        CropAnalysisRequest request,
        IProgress<double>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(request.Candidate.ShadowUrl))
        {
            return null;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                request.CancellationToken);
            timeout.CancelAfter(Timeout);
            B2LiteShadowService.B2LiteActivity activity =
                await PersistentWorker.AnalyzeAsync(
                    request.Candidate.ShadowUrl, timeout.Token).ConfigureAwait(false);
            return CropRegionCalculator.FromActivity(activity, request.Candidate.VideoId);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            MfLog.Write(
                "crop-precompute: persistent worker failed · " + ex.GetType().Name +
                " · " + ex.Message);
            // Never let the one-shot fallback bypass the playback gate and
            // start a second NVDEC process beside current-video B2.
            if (B2NvdecCoordinator.PlaybackActive)
            {
                return null;
            }
            return await AnalyzeOneShotAsync(request, progress).ConfigureAwait(false);
        }
    }

    private static async Task<CropRegion?> AnalyzeOneShotAsync(
        CropAnalysisRequest request,
        IProgress<double>? progress)
    {
        using var shadow = new B2LiteShadowService();
        var completion = new TaskCompletionSource<B2LiteShadowService.B2LiteActivity>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        void OnActivity(B2LiteShadowService.B2LiteActivity activity)
        {
            if (activity.Final)
            {
                completion.TrySetResult(activity);
            }
            else
            {
                progress?.Report(activity.Frames);
            }
        }

        shadow.Activity += OnActivity;
        try
        {
            shadow.Start(request.Candidate.ShadowUrl, playback: false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
                request.CancellationToken);
            timeout.CancelAfter(Timeout);
            B2LiteShadowService.B2LiteActivity activity =
                await completion.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
            return CropRegionCalculator.FromActivity(activity, request.Candidate.VideoId);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            MfLog.Write(
                "crop-precompute: analyze failed · " + ex.GetType().Name + " · " + ex.Message);
            return null;
        }
        finally
        {
            shadow.Activity -= OnActivity;
            shadow.Stop();
        }
    }
}
#endif
