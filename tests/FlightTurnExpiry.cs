using Apap.Games.AzurPromilia;

namespace Apap.Algorithms;

internal static partial class Program
{
    private static void FlightTurnExpiry()
    {
        // No camera in this cell. The stationary marker stays at 303 even as the camera turns.
        var course = new MouseCourse();
        Check(MouseCourse.CloudArrow(182, 178.5, 760, 320, 100) == 182 &&
            MouseCourse.CloudArrow(359, 2, 800, 400, 0) == 359, "cloud arrow agrees with fresh displacement across north");
        Check(MouseCourse.CloudArrow(83, 237, 1000, 800, 100) == null &&
            MouseCourse.CloudArrow(182, 178, 630, 410, 0) == null &&
            MouseCourse.CloudArrow(182, 178, 1200, 240, 260) == null &&
            MouseCourse.CloudArrow(182, 178, 1200, 520, 410) == null &&
            MouseCourse.CloudArrow(null, 178, 1200, 520, 0) == null,
            "cloud steering rejects side motion, startup, stale or absent evidence");
        course.Observe(null, null, 303, 0);
        for (int i = 0; i < 7; i++)
        {
            long stamp = i * 380;
            int pixels = Geometry.TurnPixels(Geometry.Turn(course.Angle!.Value, 142), 20);
            course.Turn(pixels, 20, flight: true, inPlaceAt: stamp);
            Check(course.Observe(null, null, 303, stamp + 380) == 303 - 23 * (i + 1),
                $"blind high-PPD flight turn {i + 1} keeps the integrated bearing");
        }
        Check(course.Observe(null, null, 303, 3660) == 142 &&
            course.Observe(null, 144, 303, 3700) == 144 && course.Age(3700) == 0,
            "after turning, forward motion has time to supply a measured arrow");

        // The last correction is below the pixel cap and earns no extra time.
        course.Seed(303, 0);
        for (int i = 0; i < 7; i++)
        {
            int pixels = Geometry.TurnPixels(Geometry.Turn(course.Angle!.Value, 148), 19.94);
            course.Turn(pixels, 19.94, flight: true, inPlaceAt: i * 380);
            course.Observe(null, null, 303, (i + 1) * 380);
        }
        Check(course.Observe(null, null, 303, 3700) is double bearing && Math.Abs(bearing - 148) < .06 &&
            course.TurnCreditMs == 2280, "19.94 PPD: six clipped turns and one partial correction survive forward settling");

        course.Seed(100, 0);
        course.Observe(new(270, .8, .1), null, 100, 2300);
        course.BrakeForTurn(2300);
        Check(course.Observe(new(270, .8, .1), null, 280, 2680) == 100 && course.TurnCreditMs == 320,
            "a braking arrow cannot replace the bearing; only the 320 ms brake is credited");
        for (int i = 0; i < 7; i++)
        {
            long stamp = 2680 + i * 380;
            course.Turn(460, 20, flight: true, inPlaceAt: stamp);
            Check(course.Observe(new(270, .8, .1), null, 280, stamp + 380) == 100 + 23 * (i + 1),
                $"weak camera after braking keeps turn {i + 1}");
        }
        Check(course.TurnCreditMs == 2980 && course.Observe(null, null, 280, 5481) == null,
            "braking does not restart the original heading clock");

        course.Seed(100, 0);
        course.BrakeForTurn(0);
        course.Observe(null, null, 280, 320);
        for (int i = 0; i < 10; i++)
        {
            course.Turn(460, 20, flight: true, inPlaceAt: 320 + i * 400);
            course.Observe(null, null, 100, 320 + (i + 1) * 400);
        }
        Check(course.TurnCreditMs == 3000 && course.Observe(null, null, 100, 5501) == null,
            "braking and turns share one capped budget per measured fix");
        course.Turn(460, 20, flight: true, inPlaceAt: 5501);
        Check(course.Observe(null, null, 100, 5700) == null, "late turns and old arrows cannot revive an expired course");

        bool Expired(int pixels = 460, bool flight = true, long? inPlaceAt = 2300, long next = 2650, bool reset = false)
        {
            course.Seed(100, 0);
            course.Turn(pixels, 20, flight, inPlaceAt);
            if (reset) course.Reset(keep: true);
            return course.Observe(null, null, 100, next) == null;
        }
        Check(!Expired(), "new measurement replenishes the turn budget");
        Check(Expired(next: 2801) && course.TurnCreditMs == 0, "no compensation across a capture gap");
        Check(Expired(inPlaceAt: 2501) && course.TurnCreditMs == 0, "expired turns cannot spend unused credit");
        course.BrakeForTurn(2650);
        Check(course.Observe(null, null, 100, 2970) == null && course.TurnCreditMs == 0,
            "expired brakes cannot spend unused credit");
        course.Seed(100, 0);
        course.BrakeForTurn(2300);
        Check(course.Observe(null, null, 280, 2801) == null && course.TurnCreditMs == 0,
            "braking cannot cover a capture gap");
        Check(Expired(flight: false) && Expired(inPlaceAt: null) && Expired(pixels: 100) && Expired(reset: true),
            "ground, moving, small and interrupted turns do not delay expiry");
        Check(MouseCourse.TurnLimit(3.2) == 10 && MouseCourse.TurnLimit(12.0) == 10 &&
            MouseCourse.TurnLimit(20.0) == 16 && MouseCourse.TurnLimit(80.0) == 18 &&
            MouseCourse.TurnLimit(double.NaN) == 10 && MouseCourse.TurnLimit(0) == 10,
            "MouseCourse.TurnLimit preserves 10 at low ppd, scales for high ppd, and stays bounded");
    }
}
