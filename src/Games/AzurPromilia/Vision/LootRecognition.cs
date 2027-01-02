using Apap.Core;
using Apap.Games.AzurPromilia.Vision;

namespace Apap.Games.AzurPromilia
{
    public sealed partial class GameSession
    {
        public ValueTask<LootItem?> ReadLootAsync(Frame frame, LootRow row, CancellationToken cancel) =>
            _vision.ReadLootAsync(frame, row, cancel);
    }
}

namespace Apap.Games.AzurPromilia.Vision
{
    public sealed partial class GameVision
    {
        public async ValueTask<LootItem?> ReadLootAsync(Frame frame, LootRow row, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (!rules.Products.TryGetValue("lootCurrency", out var currency) ||
                !rules.Products.TryGetValue("lootEssence", out var essence)) return null;
            IReadOnlyList<TextHit>? hits = null;
            if (Model() is { } reader)
            {
                using var pixels = frame.View();
                hits = reader.Read(pixels, row.Bounds, cancel, singleLine: true);
            }
            hits ??= await readText(frame, row.Bounds, rules.Locale, cancel).ConfigureAwait(false);
            cancel.ThrowIfCancellationRequested();
            return InteractionRows.Lines(hits, row.Bounds) is [var line]
                ? LootFeed.Parse(line, currency, essence) : null;
        }
    }
}
