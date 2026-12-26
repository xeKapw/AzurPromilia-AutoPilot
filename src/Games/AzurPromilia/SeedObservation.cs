using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia;

public sealed partial class GameSession
{
    // Small price and quantity labels need the bundled reader even with system OCR selected.
    private ValueTask<IReadOnlyList<TextHit>> ReadSeedText(Frame frame, PixelRect area, string locale, CancellationToken token)
    {
        if (Settings.OcrEngine == "windows" && RecheckText(frame, area, token) is { Count: > 0 } local)
            return ValueTask.FromResult(local);
        return ReadHudText(frame, area, locale, token);
    }

    public ValueTask<Dictionary<string, PixelRect>> SeedStoreAsync(Frame frame, CancellationToken token) =>
        SeedStoreVision.ReadAsync(frame, ReadSeedText, token);

    // The shop owns its prompts. Ordinary popup recovery must never accept or dismiss a transaction.
    public async ValueTask<Scene?> SeedShopAsync(Frame? frame, RunContext run, bool travelling, CancellationToken token)
    {
        if (!ReadyFrame(frame, run, token, true) || frame == null || !IsCurrent(frame)) return null;
        if (travelling && _vision.TeleportCrest(frame))
        {
            Interrupt(run, "session.loading");
            _waitUntil = run.NowMs + 1000;
            return null;
        }
        var hits = await SeedShopVision.ReadAsync(frame, ReadSeedText, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!IsCurrent(frame)) return null;
        string page = hits.ContainsKey("shop") ? "seed.buy" : hits.ContainsKey("homeInside") ? "seed.approach" : "ap.unknown";
        run.Update(run.Live with { Page = page, Overlay = "", PageCapture = frame.CaptureId,
            PageMs = frame.CapturedMs, PageSource = frame.Source });
        return new(frame.Sequence, page, null, hits);
    }
}
