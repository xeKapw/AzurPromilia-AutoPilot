using Apap.Core;
using Apap.Desktop;
using Apap.Games.AzurPromilia;
using System.Text.Json;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void CheckTurnLearning()
    {
        var profile = new TurnProfile("GAME", InputChannel.SendInput, 3.2);
        CheckCalibrationCaches(profile);
        var flight = new TurnCalibration(profile with { Initial = 12.6 });
        Check(!flight.Observe(-385, -175) && flight.PixelsPerDegree == 12.6,
            "one inverted camera cone cannot change the first flight turn");
        Check(flight.Observe(-396, -180) && flight.Estimate.Learned != null,
            "a corroborated scale change can still be learned");
        var learning = new TurnCalibration(profile);
        Check(!learning.Observe(120, -30) && !learning.Observe(120, double.NaN) &&
            !learning.Observe(10, 5) && !learning.Observe(120, 2), "ignore invalid angular measurements");
        Check(learning.Observe(180, 30) && learning.Estimate.Learned == null, "one turn is provisional");
        Check(learning.Observe(60, 20) && learning.Estimate.Learned == null, "conflicting turns are not persisted");
        Check(learning.Observe(-126, -21) && learning.Estimate.Learned == 6, "two consistent turns reject the outlier");
        var saved = JsonSerializer.Deserialize<TurnEstimate>(
            JsonSerializer.Serialize(learning.Estimate, JsonFile.Options), JsonFile.Options)!;
        var restored = new TurnCalibration(profile, saved);
        Check(Geometry.TurnPixels(30, restored.PixelsPerDegree) == 180, "first turn after restart uses learned scale");
        Check(!restored.Observe(300, 10) && restored.PixelsPerDegree == 6, "bad frame cannot overwrite learned scale");
        Check(new TurnCalibration(profile with { Initial = 5 }, saved).PixelsPerDegree == 5, "manual override");
        Check(new TurnCalibration(profile with { Channel = InputChannel.PostMessage }, saved).Estimate.Learned == null,
            "input channel change invalidates calibration");
        Check(new TurnCalibration(profile with { Process = "OTHER" }, saved).Estimate.Learned == null,
            "client change invalidates calibration");
        Check(new TurnCalibration(profile, saved with { Learned = 500 }).PixelsPerDegree == profile.Initial,
            "discard out of range calibration");
    }

    private static void CheckCalibrationCaches(TurnProfile profile)
    {
        var local = CalibrationCache.FolderFor("data", false, false);
        var cloud = CalibrationCache.FolderFor("data", false, true);
        var child = CalibrationCache.FolderFor("data", true, false);
        Check(local == "data" && new[] { local, cloud, child }.Distinct().Count() == 3,
            "keep desktop data in place and isolate both remote modes");
        Check(CalibrationCache.FolderFor("data", true, true) == child,
            "child worker ignores cloud preference from the shared settings");
        Check(CalibrationCache.FolderFor(Path.Combine("data", "ja-JP"), false, true) != cloud,
            "cloud estimates remain scoped to the game client");
        var now = DateTimeOffset.UtcNow;
        var desktop = new CalibrationCache(local, profile, new(profile, 11), new(800, null, false, now));
        var session = new CalibrationCache(child, profile, new(profile, 9), new(950, null, false, now));
        var stream = new CalibrationCache(cloud, profile, null, null);
        Check(stream.Turn.Estimate.Learned == null && stream.Panel == null &&
            stream.Speed.Effective(0) == FlightSpeed.ReferencePanel, "unseen device starts with configured defaults");
        stream.Turn.Observe(180, 30);
        stream.Turn.Observe(180, 30);
        stream.Speed.Launch(0);
        stream.Speed.Observe(500, 855, now);
        stream.Speed.Observe(3500, 855, now);
        var restored = new CalibrationCache(cloud, profile, stream.Turn.Estimate, stream.Speed.Estimate);
        Check(restored.Panel == 855 && restored.Turn.Estimate.Learned == 6, "restore both cloud estimates together");
        restored.ResetTurn(profile);
        Check(restored.Turn.Estimate.Learned == null && restored.Panel == 855 &&
            desktop.Turn.Estimate.Learned == 11 && desktop.Panel == 800 &&
            session.Turn.Estimate.Learned == 9 && session.Panel == 950,
            "reset only the selected turn estimate without clearing mount speed or other devices");
        var stale = new CalibrationCache(child, profile with { Initial = 5 }, session.Turn.Estimate,
            new(950, null, false, now.AddDays(-8)));
        Check(stale.Turn.Estimate.Learned == null && stale.Panel == null,
            "device caches retain profile validation and seven-day speed expiry");
    }
}
