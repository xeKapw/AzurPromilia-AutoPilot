namespace Apap.Core;

public sealed partial class Engine
{
    private Job? _visitJob;

    private async Task VisitAtBoundary(Func<Job, IActivity> create, CancellationToken lifetime)
    {
        if (_dueVisits == null) return;
        lifetime.ThrowIfCancellationRequested();
        foreach (var job in _dueVisits())
        {
            using var activity = create(job);
            var visit = new RunContext(Interlocked.Increment(ref _id), _journal, _log, _send) { Plugin = job.Plugin };
            var previous = _run;
            var prior = (_label, _count, _round);
            lock (_gate)
            {
                lifetime.ThrowIfCancellationRequested();
                if (_lease != 0) _revoke(_lease);
                _lease = 0;
                _run = visit;
                _visitJob = job;
                (_label, _count, _round) = (activity.Label, activity.Count, 1);
            }
            try
            {
                _log.Add("hatch.waking", visit.LogContext);
                await ExecuteRound(activity, visit, lifetime, false).ConfigureAwait(false);
            }
            finally
            {
                lock (_gate)
                {
                    if (_lease != 0) _revoke(_lease);
                    _lease = 0;
                    _run = previous;
                    _visitJob = null;
                    (_label, _count, _round) = prior;
                }
            }
        }
    }
}
