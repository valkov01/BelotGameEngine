namespace Belot.WebApi;

using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Options;

internal sealed class TeamMatchV2RateLimiter(
    IOptions<TeamMatchV2Options> options,
    TimeProvider timeProvider)
{
    private readonly object gate = new();

    private readonly Dictionary<string, Partition> partitions =
        new(StringComparer.Ordinal);

    private readonly SemaphoreSlim concurrency =
        new(
            options.Value.IngressConcurrencyLimit,
            options.Value.IngressConcurrencyLimit);

    private DateTimeOffset nextCleanup = DateTimeOffset.MinValue;

    public Attempt AcquireIngress(string? ipAddress)
    {
        var settings = options.Value;
        var now = timeProvider.GetUtcNow();
        var partition = "i" + Hash(ipAddress ?? "unknown");
        TimeSpan retryAfter;
        lock (this.gate)
        {
            this.CleanUp(now);
            var quota = this.GetPartition(
                partition,
                now,
                settings.MaximumPartitions,
                out retryAfter);
            if (quota is null)
            {
                return Attempt.Rejected(
                    "team-match-v2-ingress-ip",
                    HashDisplay(ipAddress));
            }

            retryAfter = quota.Check(
                now,
                settings.IngressIpPerMinute,
                settings.IngressIpPerHour);
            if (retryAfter > TimeSpan.Zero)
            {
                return Attempt.Rejected(
                    "team-match-v2-ingress-ip",
                    HashDisplay(ipAddress),
                    retryAfter);
            }

            quota.Consume();
        }

        if (!this.concurrency.Wait(0))
        {
            return Attempt.Rejected(
                "team-match-v2-ingress-concurrency",
                HashDisplay(ipAddress),
                TimeSpan.FromSeconds(1));
        }

        return Attempt.Accepted(new Release(this.concurrency));
    }

    public Attempt AcquireAuthenticated(
        string userId,
        TeamMatchV2RateKind kind)
    {
        var settings = options.Value;
        var prefix = kind == TeamMatchV2RateKind.Read ? "r" : "a";
        var partition = prefix + "u" + Hash(userId);
        var minuteLimit = kind == TeamMatchV2RateKind.Read
            ? settings.GameplayReadUserPerMinute
            : settings.GameplayActionUserPerMinute;
        var hourLimit = kind == TeamMatchV2RateKind.Read
            ? settings.GameplayReadUserPerHour
            : settings.GameplayActionUserPerHour;
        var policy = kind == TeamMatchV2RateKind.Read
            ? "team-match-v2-read-user"
            : "team-match-v2-action-user";
        var now = timeProvider.GetUtcNow();
        lock (this.gate)
        {
            this.CleanUp(now);
            var quota = this.GetPartition(
                partition,
                now,
                settings.MaximumPartitions,
                out var retryAfter);
            if (quota is null)
            {
                return Attempt.Rejected(
                    policy,
                    RateLimitDiagnostics.HashPartition(userId));
            }

            retryAfter = quota.Check(now, minuteLimit, hourLimit);
            return retryAfter > TimeSpan.Zero
                ? Attempt.Rejected(
                    policy,
                    RateLimitDiagnostics.HashPartition(userId),
                    retryAfter)
                : Attempt.AllowAndConsume(quota);
        }
    }

    private Partition? GetPartition(
        string key,
        DateTimeOffset now,
        int maximumPartitions,
        out TimeSpan retryAfter)
    {
        if (this.partitions.TryGetValue(key, out var partition))
        {
            retryAfter = TimeSpan.Zero;
            return partition;
        }

        if (this.partitions.Count >= maximumPartitions)
        {
            retryAfter = TimeSpan.FromMinutes(1);
            return null;
        }

        retryAfter = TimeSpan.Zero;
        this.partitions.Add(key, partition = new Partition(now));
        return partition;
    }

    private void CleanUp(DateTimeOffset now)
    {
        if (now < this.nextCleanup)
        {
            return;
        }

        foreach (var key in this.partitions
                     .Where(entry => now - entry.Value.LastSeen >= TimeSpan.FromHours(1))
                     .Select(entry => entry.Key)
                     .ToArray())
        {
            this.partitions.Remove(key);
        }

        this.nextCleanup = now.AddMinutes(1);
    }

    private static string Hash(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string HashDisplay(string? value) =>
        RateLimitDiagnostics.HashPartition(value ?? "unknown");

    internal sealed class Attempt : IDisposable
    {
        private IDisposable? release;

        private Attempt(
            bool isAccepted,
            string? policy,
            string? partition,
            TimeSpan retryAfter,
            IDisposable? release = null)
        {
            this.IsAccepted = isAccepted;
            this.Policy = policy;
            this.Partition = partition;
            this.RetryAfter = retryAfter;
            this.release = release;
        }

        public bool IsAccepted { get; }

        public string? Policy { get; }

        public string? Partition { get; }

        public TimeSpan RetryAfter { get; }

        public static Attempt Accepted(IDisposable release) =>
            new(true, null, null, TimeSpan.Zero, release);

        public static Attempt AllowAndConsume(Partition partition)
        {
            partition.Consume();
            return new Attempt(true, null, null, TimeSpan.Zero);
        }

        public static Attempt Rejected(
            string policy,
            string partition,
            TimeSpan? retryAfter = null) =>
            new(
                false,
                policy,
                partition,
                retryAfter ?? TimeSpan.FromMinutes(1));

        public void Dispose() =>
            Interlocked.Exchange(ref this.release, null)?.Dispose();
    }

    internal sealed class Partition(DateTimeOffset now)
    {
        private DateTimeOffset minuteStart = now;

        private DateTimeOffset hourStart = now;

        private int minuteCount;

        private int hourCount;

        public DateTimeOffset LastSeen { get; private set; } = now;

        public TimeSpan Check(
            DateTimeOffset current,
            int minuteLimit,
            int hourLimit)
        {
            this.LastSeen = current;
            if (current - this.minuteStart >= TimeSpan.FromMinutes(1))
            {
                this.minuteStart = current;
                this.minuteCount = 0;
            }

            if (current - this.hourStart >= TimeSpan.FromHours(1))
            {
                this.hourStart = current;
                this.hourCount = 0;
            }

            var minuteWait = this.minuteCount >= minuteLimit
                ? this.minuteStart.AddMinutes(1) - current
                : TimeSpan.Zero;
            var hourWait = this.hourCount >= hourLimit
                ? this.hourStart.AddHours(1) - current
                : TimeSpan.Zero;
            return minuteWait > hourWait ? minuteWait : hourWait;
        }

        public void Consume()
        {
            this.minuteCount++;
            this.hourCount++;
        }
    }

    private sealed class Release(SemaphoreSlim semaphore) : IDisposable
    {
        private int released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref this.released, 1) == 0)
            {
                semaphore.Release();
            }
        }
    }
}
