namespace Kestrel.Transport.IoUring.Benchmarks;

/// <summary>A geometric mean of paired ratios with one-sided 95% confidence bounds on each side.</summary>
public readonly record struct RatioEstimate(double Ratio, double Lower, double Upper, int Pairs)
{
    /// <summary>From paired samples: the ratio of each pair, on a log scale so that 2x and 0.5x weigh the same.</summary>
    public static RatioEstimate FromRatios(IReadOnlyCollection<double> ratios)
    {
        double[] logs = ratios.Select(static x => Math.Log(x)).ToArray();
        double mean = logs.Average();
        if (logs.Length < 2)
            return new(Math.Exp(mean), 0, double.PositiveInfinity, logs.Length);

        double variance = logs.Sum(x => (x - mean) * (x - mean)) / (logs.Length - 1);
        double half = StudentT95(logs.Length - 1) * Math.Sqrt(variance / logs.Length);
        return new(Math.Exp(mean), Math.Exp(mean - half), Math.Exp(mean + half), logs.Length);
    }

    /// <summary>
    /// The equal-weight geometric mean of several cells. Cells are independent, so their variances add; the smallest number of
    /// pairs sets the degrees of freedom, which errs on the wide side.
    /// </summary>
    public static RatioEstimate Combine(IReadOnlyCollection<IReadOnlyCollection<double>> cells)
    {
        double mean = 0, variance = 0;
        int smallest = int.MaxValue;
        foreach (IReadOnlyCollection<double> cell in cells)
        {
            double[] logs = cell.Select(static x => Math.Log(x)).ToArray();
            double cellMean = logs.Average();
            mean += cellMean / cells.Count;
            variance += logs.Sum(x => (x - cellMean) * (x - cellMean)) / (logs.Length - 1) / logs.Length / cells.Count / cells.Count;
            smallest = Math.Min(smallest, logs.Length);
        }

        double half = StudentT95(smallest - 1) * Math.Sqrt(variance);
        return new(Math.Exp(mean), Math.Exp(mean - half), Math.Exp(mean + half), smallest);
    }

    // One-sided 95% quantiles of Student's t for 1 to 30 degrees of freedom, then the usual expansion around the normal one.
    private static readonly double[] s_t95 =
    [
        6.314, 2.920, 2.353, 2.132, 2.015, 1.943, 1.895, 1.860, 1.833, 1.812,
        1.796, 1.782, 1.771, 1.761, 1.753, 1.746, 1.740, 1.734, 1.729, 1.725,
        1.721, 1.717, 1.714, 1.711, 1.708, 1.706, 1.703, 1.701, 1.699, 1.697,
    ];

    private static double StudentT95(int degreesOfFreedom)
    {
        if (degreesOfFreedom <= s_t95.Length)
            return s_t95[degreesOfFreedom - 1];

        const double z = 1.6449;
        return z + (z * z * z + z) / (4 * degreesOfFreedom);
    }
}
