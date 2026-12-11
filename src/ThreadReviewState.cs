namespace T3Watcher;

internal enum ThreadGroup
{
    Hidden,
    Running,
    Processing,
    Completed,
}

internal sealed class ThreadReviewState
{
    private const int MissingHistoryLimit = 512;

    private sealed class Review
    {
        public string? RunKey { get; set; }
        public string? NotifiedRunKey { get; set; }
        public ThreadGroup Group { get; set; }
        public bool Unread { get; set; }
        public bool TimingCompleted { get; set; }
        public long LastSeenSnapshot { get; set; }
        public DateTimeOffset? CreatedAt { get; set; }
    }

    private readonly Dictionary<string, Review> reviews = new(StringComparer.Ordinal);
    private DateTimeOffset? baselineAt;
    private DateTimeOffset? latestEvictedCreation;
    private long snapshotId;

    public IReadOnlyList<ThreadRow> Observe(IReadOnlyList<ThreadRow> rows)
    {
        List<ThreadRow>? finished = null;
        bool hasBaseline = baselineAt is not null;
        long currentSnapshot = ++snapshotId;
        foreach (var row in rows)
        {
            bool firstSeen = !reviews.TryGetValue(row.Id, out var review);
            bool timingFinished = row.TimingCompleted &&
                (review is null || !review.TimingCompleted || IsNewRun(review, row));
            bool finishedRun = !row.IsActive && (timingFinished || (review is not null &&
                (review.Group is ThreadGroup.Running or ThreadGroup.Hidden || IsNewRun(review, row))));
            if (review is null)
            {
                review = new Review { Group = hasBaseline ? ThreadGroup.Processing : ThreadGroup.Completed, Unread = hasBaseline };
                reviews.Add(row.Id, review);
            }

            review.RunKey = row.RunKey ?? review.RunKey;
            review.TimingCompleted = row.TimingCompleted;
            review.CreatedAt ??= row.CreatedAt;
            review.LastSeenSnapshot = currentSnapshot;
            if (row.IsActive)
            {
                review.Group = ActiveGroup(row);
                review.Unread = false;
                continue;
            }
            if (finishedRun)
            {
                review.Group = ThreadGroup.Processing;
                review.Unread = true;
            }

            // Old restored rows can look first-seen after eviction. Keep their completion quiet.
            bool newThread = firstSeen && row.CreatedAt >= baselineAt &&
                (latestEvictedCreation is null || row.CreatedAt > latestEvictedCreation);
            // Individual timing runs enter review quietly.
            if (hasBaseline && (finishedRun || newThread) && row.Activity != SessionActivity.Timing &&
                (row.Status is "completed" or "failed") && RememberNotification(review))
                (finished ??= []).Add(row);
        }

        TrimMissingHistory(rows.Count, currentSnapshot);
        baselineAt ??= DateTimeOffset.UtcNow;
        return finished ?? (IReadOnlyList<ThreadRow>)[];
    }

    private void TrimMissingHistory(int currentCount, long currentSnapshot)
    {
        int extra = reviews.Count - currentCount - MissingHistoryLimit;
        if (extra <= 0) return;

        var expired = reviews.Where(entry => entry.Value.LastSeenSnapshot != currentSnapshot)
            .OrderBy(entry => entry.Value.LastSeenSnapshot).Take(extra).ToArray();
        foreach (var (id, review) in expired)
        {
            if (review.CreatedAt is { } createdAt && (latestEvictedCreation is null || createdAt > latestEvictedCreation))
                latestEvictedCreation = createdAt;
            reviews.Remove(id);
        }
        if (reviews.EnsureCapacity(0) / 2 > reviews.Count) reviews.TrimExcess();
    }

    public ThreadGroup GroupFor(ThreadRow row) => row.IsActive
        ? ActiveGroup(row)
        : TerminalReview(row)?.Group ?? ThreadGroup.Hidden;

    public bool IsUnread(ThreadRow row) => TerminalReview(row) is { Group: ThreadGroup.Processing, Unread: true };

    public bool MarkViewed(ThreadRow row)
    {
        if (TerminalReview(row) is not { Group: ThreadGroup.Processing, Unread: true } review) return false;
        review.Unread = false;
        return true;
    }

    public bool Toggle(ThreadRow row)
    {
        if (TerminalReview(row) is not { } review) return false;
        review.Group = review.Group == ThreadGroup.Processing ? ThreadGroup.Completed : ThreadGroup.Processing;
        review.Unread = false;
        return true;
    }

    private Review? TerminalReview(ThreadRow row) =>
        !row.IsActive && reviews.TryGetValue(row.Id, out var review) &&
        review.Group is ThreadGroup.Processing or ThreadGroup.Completed && !IsNewRun(review, row)
            ? review
            : null;

    private static ThreadGroup ActiveGroup(ThreadRow row) =>
        row.Status == "running" || row.Activity == SessionActivity.Compacting ? ThreadGroup.Running : ThreadGroup.Hidden;

    private static bool RememberNotification(Review review)
    {
        if (review.RunKey is null) return true;
        if (review.NotifiedRunKey == review.RunKey) return false;
        review.NotifiedRunKey = review.RunKey;
        return true;
    }

    private static bool IsNewRun(Review previous, ThreadRow row) =>
        previous.RunKey is not null && row.RunKey is not null && previous.RunKey != row.RunKey;
}
