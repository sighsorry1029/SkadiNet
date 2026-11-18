using System;
using SkadiNet;

internal static class Program
{
    private const int Cap = 64 * 1024;
    private const int Floor = 10 * 1024;
    private static int _checks;

    private static int Main()
    {
        try
        {
            CongestionAndRecovery();
            IdleAndHealthyLinks();
            QueueSemantics();
            CadenceAndBounds();
            InvalidAndStale();
            DecisionReasons();
            Console.WriteLine("PASS: " + _checks + " deterministic adaptive window assertions.");
            Console.WriteLine("Linked production policy; fixture observations only. No native transport or gameplay execution.");
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private static TransportObservation Sample(double time, float rate = 150000, float quality = 1,
        int pending = 0, int unacked = 0, float rtt = 100)
    {
        return new TransportObservation
        {
            TimestampSeconds = time, RttMs = rtt, OutBytesPerSecond = rate,
            LocalQuality = 1, RemoteQuality = quality, PendingBytes = pending, UnackedBytes = unacked
        };
    }

    private static int Select(AdaptiveWindowState state, TransportObservation sample, int cap = Cap)
        => state.Select(sample, sample.TimestampSeconds, cap, 0.065);

    private static void Check(bool result, string message)
    {
        _checks++;
        if (!result) throw new InvalidOperationException(message);
    }

    private static AdaptiveWindowState Reduced(out int window)
    {
        var state = new AdaptiveWindowState();
        Select(state, Sample(1, quality: 0.8f));
        window = Select(state, Sample(2, quality: 0.8f));
        Check(window < Cap, "sustained remote loss reduces admission");
        return state;
    }

    private static void CongestionAndRecovery()
    {
        var state = new AdaptiveWindowState();
        Check(Select(state, Sample(1, quality: 0.8f)) == Cap, "one poor sample does not reduce window");
        int previous = Cap;
        for (int second = 2; second <= 12; second++)
        {
            int window = Select(state, Sample(second, quality: 0.8f));
            Check(window >= Floor && window <= previous, "persistent loss stays above minimum and does not grow");
            Check(window >= Math.Min(previous, Math.Max(Floor, (int)Math.Floor(previous * 0.75))), "loss cut is at most one quarter per second");
            previous = window;
        }
        Check(previous == Floor, "persistent loss reaches bounded floor");
        Check(Select(state, Sample(13)) == Floor, "recovery waits through first healthy sample");
        Check(Select(state, Sample(14)) == Floor, "recovery waits through second healthy sample");
        int recovering = Select(state, Sample(15, rate: 2048));
        Check(recovering > Floor && recovering - Floor <= Math.Max(2048, Cap * 0.05), "low but active throughput can recover without BDP self lock");
        for (int second = 16; second <= 45; second++)
        {
            int next = Select(state, Sample(second, rate: 2048));
            Check(next >= recovering && next <= Cap, "healthy recovery remains monotone and capped");
            Check(next - recovering <= Math.Max(2048, Cap * 0.05), "recovery probe is bounded");
            recovering = next;
        }
        Check(recovering == Cap, "healthy active peer recovers original slider allowance");
    }

    private static void IdleAndHealthyLinks()
    {
        int window;
        AdaptiveWindowState state = Reduced(out window);
        for (int second = 3; second < 30; second++)
            Check(Select(state, Sample(second, rate: 0, quality: 0)) == window, "idle poor quality alone cannot repeatedly shrink window");

        var highPing = new AdaptiveWindowState();
        for (int second = 1; second <= 20; second++)
            Check(Select(highPing, Sample(second, rate: 2048, rtt: 1500)) == Cap, "high RTT and low demand alone are not congestion");

        var unknownQuality = new AdaptiveWindowState();
        for (int second = 1; second <= 5; second++)
        {
            TransportObservation sample = Sample(second, quality: -1);
            sample.LocalQuality = -1;
            Check(Select(unknownQuality, sample) == Cap, "unknown quality does not mean loss");
        }
        var inboundLoss = new AdaptiveWindowState();
        for (int second = 1; second <= 5; second++)
        {
            TransportObservation sample = Sample(second);
            sample.LocalQuality = 0.4f;
            Check(Select(inboundLoss, sample) == Cap, "inbound quality alone does not reduce outbound window");
        }
    }

    private static void QueueSemantics()
    {
        var backlog = new AdaptiveWindowState();
        Check(Select(backlog, Sample(1, rate: 20000, pending: 32000)) == Cap, "one queued burst is tolerated");
        Check(Select(backlog, Sample(2, rate: 20000, pending: 32000)) < Cap, "sustained long pending delay reduces window");

        var ackWait = new AdaptiveWindowState();
        for (int second = 1; second <= 8; second++)
            Check(Select(ackWait, Sample(second, rate: 20000, unacked: 1000000, rtt: 1000)) == Cap,
                "unacked reliable bytes are not pending queue delay");

        var draining = new AdaptiveWindowState();
        Select(draining, Sample(1, rate: 20000, pending: 64000));
        Check(Select(draining, Sample(2, rate: 20000, pending: 40000)) == Cap,
            "rapidly draining queue does not confirm congestion");
        Check(Select(draining, Sample(3, rate: 20000, pending: 20000)) == Cap,
            "draining queue continues without penalty");

        var stalled = new AdaptiveWindowState();
        Select(stalled, Sample(1, rate: 0, pending: 20000));
        Check(Select(stalled, Sample(2, rate: 0, pending: 20000)) < Cap,
            "zero actual throughput with queued work is stalled, not idle");

        var rttAllowance = new AdaptiveWindowState();
        for (int second = 1; second <= 4; second++)
            Check(Select(rttAllowance, Sample(second, rate: 20000, pending: 20000, rtt: 1000)) == Cap,
                "pending delay threshold accounts for measured RTT");
    }

    private static void CadenceAndBounds()
    {
        int held;
        AdaptiveWindowState state = Reduced(out held);
        TransportObservation cached = Sample(2, quality: 0.8f);
        for (int i = 1; i < 100; i++)
            Check(state.Select(cached, 2 + i * 0.005, Cap, 0.065) == held,
                "repeated cached samples do not accelerate control");
        Check(state.Select(Sample(2.5, quality: 0.8f), 2.5, Cap, 0.065) == held,
            "new native sample before control interval cannot accelerate cut");
        Check(state.Select(Sample(1.5, quality: 0.8f), 2.6, Cap, 0.065) == held,
            "out of order sample cannot accelerate cut");
        Check(state.Select(cached, 2.7, 12000, 0.065) == 12000, "lower slider cap applies to cached window immediately");
        Check(state.Select(cached, 2.8, 4096, 0.065) == 4096, "small caller cap remains strict even below floor");
        Check(state.Select(cached, 2.9, 0, 0.065) == 0, "disabled caller cap clears window");
        Check(Select(state, Sample(3)) == Cap, "re-enable starts with fresh static allowance");

        var independent = new AdaptiveWindowState();
        Check(Select(independent, Sample(3)) == Cap, "another peer does not inherit penalty");
        Check(Select(state, Sample(4, quality: 0.8f), int.MaxValue) <= int.MaxValue,
            "large configured caps cannot overflow control arithmetic");

        var frequent = new AdaptiveWindowState();
        var infrequent = new AdaptiveWindowState();
        TransportObservation first = Sample(1, rate: 200000, quality: 0.8f);
        Select(frequent, first);
        Select(infrequent, first);
        for (double now = 1.065; now < 2; now += 0.065)
            frequent.Select(first, now, Cap, 0.065);
        int fastWindow = Select(frequent, Sample(2, rate: 200000, quality: 0.8f));
        int slowWindow = Select(infrequent, Sample(2, rate: 200000, quality: 0.8f));
        Check(slowWindow > fastWindow && slowWindow < Cap,
            "actual longer peer service gap softens bounded BDP reduction without treating it as healthy");
    }

    private static void InvalidAndStale()
    {
        int ignored;
        AdaptiveWindowState stale = Reduced(out ignored);
        Check(stale.Select(Sample(2), 5.01, Cap, 0.065) == Cap, "stale telemetry falls back to configured cap");
        Check(Select(stale, Sample(6, quality: 0.8f)) == Cap, "stale fallback clears old penalty streak");
        AdaptiveWindowState gap = Reduced(out ignored);
        Check(Select(gap, Sample(8, quality: 0.8f)) == Cap, "long gap with fresh sample starts a new control epoch");
        AdaptiveWindowState clock = Reduced(out ignored);
        Check(Select(clock, Sample(1)) == Cap, "clock rollback resets accumulated state");

        Action<TransportObservation, double, string> invalid = (sample, now, name) =>
        {
            int old;
            AdaptiveWindowState state = Reduced(out old);
            Check(state.Select(sample, now, Cap, 0.065) == Cap, name);
        };
        TransportObservation bad = Sample(3); bad.OutBytesPerSecond = float.NaN; invalid(bad, 3, "NaN rate fallback");
        bad = Sample(3); bad.OutBytesPerSecond = float.PositiveInfinity; invalid(bad, 3, "infinite rate fallback");
        bad = Sample(3); bad.OutBytesPerSecond = -1; invalid(bad, 3, "negative rate fallback");
        bad = Sample(3); bad.RttMs = float.NaN; invalid(bad, 3, "NaN RTT fallback");
        bad = Sample(3); bad.RttMs = -1; invalid(bad, 3, "negative RTT fallback");
        bad = Sample(3); bad.PendingBytes = -1; invalid(bad, 3, "negative pending fallback");
        bad = Sample(3); bad.UnackedBytes = -1; invalid(bad, 3, "negative unacked fallback");
        bad = Sample(3); bad.RemoteQuality = float.NaN; invalid(bad, 3, "NaN quality fallback");
        bad = Sample(3); bad.LocalQuality = 1.1f; invalid(bad, 3, "invalid local quality fallback");
        bad = Sample(3); bad.RemoteQuality = -0.5f; invalid(bad, 3, "invalid unknown quality fallback");
        bad = Sample(3); bad.TimestampSeconds = double.NaN; invalid(bad, 3, "NaN timestamp fallback");
        invalid(Sample(4), 3, "future timestamp fallback");
        invalid(Sample(3), double.NaN, "invalid clock fallback");
    }

    private static void DecisionReasons()
    {
        var loss = new AdaptiveWindowState();
        Select(loss, Sample(1, quality: 0.8f));
        Check(loss.LastDecisionReason == "hold-quality-confirmation", "first quality signal reports confirmation hold");
        Select(loss, Sample(2, quality: 0.8f));
        Check(loss.LastDecisionReason == "shrink-remote-quality", "loss shrink has its own reason");
        loss.Select(Sample(2, quality: 0.8f), 2.1, Cap, 0.065);
        Check(loss.LastDecisionReason == "hold-cached-sample", "cached samples do not report repeated shrink decisions");
        loss.Select(Sample(1.9), 2.2, Cap, 0.065);
        Check(loss.LastDecisionReason == "hold-out-of-order-sample", "old samples explicitly report hold");
        loss.Select(Sample(2.3), 2.3, Cap, 0.065);
        Check(loss.LastDecisionReason == "hold-control-interval", "subinterval samples explicitly report hold");
        loss.Select(Sample(2), 2.4, 12000, 0.065);
        Check(loss.LastDecisionReason == "cap-lowered", "manual cap reduction is not attributed to congestion");
        Select(loss, Sample(3, rate: 0, quality: 0));
        Check(loss.LastDecisionReason == "hold-idle", "idle condition distinguished from congestion");
        Select(loss, Sample(4));
        Select(loss, Sample(5));
        Check(loss.LastDecisionReason == "hold-recovery-confirmation", "recovery waits for healthy evidence");
        Select(loss, Sample(6));
        Check(loss.LastDecisionReason == "recover-healthy", "healthy recovery is recorded only when window grows");
        loss.Select(Sample(6), 10, Cap, 0.065);
        Check(loss.LastDecisionReason == "fallback-stale-telemetry", "stale fallback has distinct reason");
        TransportObservation bad = Sample(10); bad.RttMs = -1;
        Select(loss, bad);
        Check(loss.LastDecisionReason == "fallback-invalid-telemetry", "invalid data is not labeled congestion");
        loss.Select(Sample(11), 11, 0, 0.065);
        Check(loss.LastDecisionReason == "fallback-disabled-cap", "disabled cap distinguished from invalid data");

        var backlog = new AdaptiveWindowState();
        Select(backlog, Sample(1, rate: 20000, pending: 32000));
        Check(backlog.LastDecisionReason == "hold-pending-confirmation", "queued burst waits for confirmation");
        Select(backlog, Sample(2, rate: 20000, pending: 32000));
        Check(backlog.LastDecisionReason == "shrink-pending", "backlog shrink distinguished from quality loss");
        Select(backlog, Sample(3, rate: 20000, pending: 15000));
        Check(backlog.LastDecisionReason == "hold-draining", "draining backlog does not count as healthy recovery");
        for (int second = 4; second < 20; second++) Select(backlog, Sample(second, quality: 0.8f));
        Check(backlog.LastWindowBytes == Floor && backlog.LastDecisionReason == "hold-minimum-window",
            "already at floor reports hold instead of another shrink");
        var healthy = new AdaptiveWindowState();
        for (int second = 1; second <= 4; second++) Select(healthy, Sample(second));
        Check(healthy.LastDecisionReason == "hold-at-cap", "already at cap reports hold instead of recovery");
    }
}
