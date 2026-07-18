namespace FastXImageBridge.Core;

public static class ReconnectSchedule
{
    private static readonly int[] DelaysInSeconds = [1, 2, 5, 10, 20, 30];

    public static TimeSpan GetDelay(int attempt, Random random)
    {
        if (attempt < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(attempt));
        }

        ArgumentNullException.ThrowIfNull(random);
        int baseSeconds = DelaysInSeconds[Math.Min(attempt, DelaysInSeconds.Length - 1)];
        double jitterMultiplier = 0.9 + (random.NextDouble() * 0.2);
        return TimeSpan.FromSeconds(baseSeconds * jitterMultiplier);
    }
}
