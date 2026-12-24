namespace Tralys.Networking.Spikes.SpeedControl;

static class Measure
{
    public static double Percentile(long[] values, double share)
    {
        if (values.Length == 0)
            return double.NaN;
        Array.Sort(values);
        return values[Math.Min(values.Length - 1, (int)(values.Length * share))];
    }
}
