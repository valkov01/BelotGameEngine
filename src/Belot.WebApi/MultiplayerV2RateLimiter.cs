namespace Belot.WebApi;

using System.Security.Cryptography;
using System.Text;

using Microsoft.Extensions.Options;

/// <summary>Bounded, process-local fixed-window budgets; PIN and link share the redemption budget.</summary>
internal sealed class MultiplayerV2RateLimiter(IOptions<MultiplayerV2Options> options, TimeProvider timeProvider)
{
    private readonly object gate = new();
    private readonly Dictionary<string, Partition> partitions = new(StringComparer.Ordinal);
    private DateTimeOffset nextCleanup = DateTimeOffset.MinValue;

    public bool TryAcquire(MultiplayerV2RateKind kind, string userId, string? ip, out TimeSpan retryAfter)
    {
        var settings = options.Value;
        var prefix = kind switch
        {
            MultiplayerV2RateKind.Create => "c",
            MultiplayerV2RateKind.Redeem => "r",
            MultiplayerV2RateKind.Mutate => "m",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var userKey = prefix + "u" + Hash(userId);
        var ipKey = prefix + "i" + Hash(ip ?? "unknown");
        var (userMinute, userHour, ipMinute, ipHour) = kind switch
        {
            MultiplayerV2RateKind.Create => (settings.CreationUserPerMinute, settings.CreationUserPerHour, settings.CreationIpPerMinute, settings.CreationIpPerHour),
            MultiplayerV2RateKind.Redeem => (settings.RedemptionUserPerMinute, settings.RedemptionUserPerHour, settings.RedemptionIpPerMinute, settings.RedemptionIpPerHour),
            MultiplayerV2RateKind.Mutate => (settings.MutationUserPerMinute, settings.MutationUserPerHour, settings.MutationIpPerMinute, settings.MutationIpPerHour),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var now = timeProvider.GetUtcNow();
        lock (this.gate)
        {
            if (now >= this.nextCleanup)
            {
                foreach (var key in this.partitions.Where(entry => now - entry.Value.LastSeen >= TimeSpan.FromHours(1))
                             .Select(entry => entry.Key).ToArray())
                {
                    this.partitions.Remove(key);
                }

                this.nextCleanup = now.AddMinutes(1);
            }

            var needed = (this.partitions.ContainsKey(userKey) ? 0 : 1) + (this.partitions.ContainsKey(ipKey) ? 0 : 1);
            if (this.partitions.Count + needed > settings.MaximumPartitions)
            {
                retryAfter = TimeSpan.FromMinutes(1);
                return false;
            }

            if (!this.partitions.TryGetValue(userKey, out var user))
            {
                this.partitions.Add(userKey, user = new Partition(now));
            }

            if (!this.partitions.TryGetValue(ipKey, out var address))
            {
                this.partitions.Add(ipKey, address = new Partition(now));
            }

            var userWait = user.Check(now, userMinute, userHour);
            var ipWait = address.Check(now, ipMinute, ipHour);
            retryAfter = userWait > ipWait ? userWait : ipWait;
            if (retryAfter > TimeSpan.Zero)
            {
                return false;
            }

            user.Consume();
            address.Consume();
            return true;
        }
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private sealed class Partition(DateTimeOffset now)
    {
        private DateTimeOffset minuteStart = now;
        private DateTimeOffset hourStart = now;
        private int minuteCount;
        private int hourCount;

        public DateTimeOffset LastSeen { get; private set; } = now;

        public TimeSpan Check(DateTimeOffset current, int minuteLimit, int hourLimit)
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

            var minuteWait = this.minuteCount >= minuteLimit ? this.minuteStart.AddMinutes(1) - current : TimeSpan.Zero;
            var hourWait = this.hourCount >= hourLimit ? this.hourStart.AddHours(1) - current : TimeSpan.Zero;
            return minuteWait > hourWait ? minuteWait : hourWait;
        }

        public void Consume()
        {
            this.minuteCount++;
            this.hourCount++;
        }
    }
}
