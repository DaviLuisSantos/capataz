namespace Capataz.Core.Budget;

/// <summary>
/// Non-negative least squares: minimizes ‖A·x − b‖ subject to x ≥ 0, by the active-set method of Lawson and Hanson
/// (Solving Least Squares Problems, 1974, ch. 23). Meant for a handful of columns: each inner step solves the
/// unconstrained problem on the passive set by Householder QR. The columns are scaled to unit norm first (the
/// problem is invariant to a positive scale of a column), so features of very different sizes do not swamp each other.
/// </summary>
public static class Nnls
{
    /// <param name="a">The rows of A (m rows of n columns).</param>
    /// <param name="b">The m targets.</param>
    /// <returns>The n non-negative coefficients.</returns>
    public static double[] Solve(IReadOnlyList<double[]> a, IReadOnlyList<double> b)
    {
        var m = a.Count;
        if (m != b.Count)
            throw new ArgumentException("A and b must have the same number of rows.");
        var n = m == 0 ? 0 : a[0].Length;
        if (a.Any(r => r.Length != n))
            throw new ArgumentException("Every row of A must have the same length.");
        var x = new double[n];
        if (m == 0 || n == 0)
            return x;

        // Unit-norm columns; a zero column keeps scale 1 and never enters the passive set.
        var scale = new double[n];
        for (var j = 0; j < n; j++)
        {
            var norm = Math.Sqrt(a.Sum(r => r[j] * r[j]));
            scale[j] = norm > 0 ? norm : 1;
        }
        var s = new double[m, n];
        for (var i = 0; i < m; i++)
            for (var j = 0; j < n; j++)
                s[i, j] = a[i][j] / scale[j];
        var y = b.ToArray();

        var bNorm = Math.Sqrt(y.Sum(v => v * v));
        var tolerance = 1e-12 * Math.Max(1, bNorm) * Math.Max(m, n);
        var passive = new bool[n];
        var z = new double[n];
        var maxOuter = 3 * n + 10;

        for (var outer = 0; outer < maxOuter; outer++)
        {
            var w = Gradient(s, y, z, m, n);
            var t = -1;
            for (var j = 0; j < n; j++)
            {
                if (!passive[j] && w[j] > tolerance && (t < 0 || w[j] > w[t]))
                    t = j;
            }
            if (t < 0)
                break;
            passive[t] = true;

            var stalled = false;
            for (var inner = 0; inner < 3 * n + 10; inner++)
            {
                var candidate = SolvePassive(s, y, passive, m, n);
                // A coefficient that comes out non-positive the moment it enters means the gradient was numerical noise.
                if (inner == 0 && candidate[t] <= 0)
                {
                    passive[t] = false;
                    stalled = true;
                    break;
                }
                var feasible = true;
                for (var j = 0; j < n; j++)
                {
                    if (passive[j] && candidate[j] <= 0)
                        feasible = false;
                }
                if (feasible)
                {
                    z = candidate;
                    break;
                }

                // Step from z towards the candidate until the first passive coefficient hits zero.
                var alpha = double.PositiveInfinity;
                for (var j = 0; j < n; j++)
                {
                    if (passive[j] && candidate[j] <= 0)
                        alpha = Math.Min(alpha, z[j] / (z[j] - candidate[j]));
                }
                for (var j = 0; j < n; j++)
                {
                    z[j] += alpha * (candidate[j] - z[j]);
                    if (passive[j] && z[j] <= tolerance)
                    {
                        passive[j] = false;
                        z[j] = 0;
                    }
                }
            }
            if (stalled)
                break;
        }

        for (var j = 0; j < n; j++)
            x[j] = passive[j] ? Math.Max(0, z[j]) / scale[j] : 0;
        return x;
    }

    /// <summary>Aᵀ(b − A·x): the direction in which each coefficient would lower the residual.</summary>
    private static double[] Gradient(double[,] a, double[] b, double[] x, int m, int n)
    {
        var residual = new double[m];
        for (var i = 0; i < m; i++)
        {
            var fit = 0.0;
            for (var j = 0; j < n; j++)
                fit += a[i, j] * x[j];
            residual[i] = b[i] - fit;
        }
        var w = new double[n];
        for (var j = 0; j < n; j++)
            for (var i = 0; i < m; i++)
                w[j] += a[i, j] * residual[i];
        return w;
    }

    /// <summary>The unconstrained least squares solution over the passive columns (the others are 0), by Householder QR.</summary>
    private static double[] SolvePassive(double[,] a, double[] b, bool[] passive, int m, int n)
    {
        var columns = Enumerable.Range(0, n).Where(j => passive[j]).ToArray();
        var k = columns.Length;
        var r = new double[m, k];
        for (var i = 0; i < m; i++)
            for (var c = 0; c < k; c++)
                r[i, c] = a[i, columns[c]];
        var q = (double[])b.Clone();

        var steps = Math.Min(m, k);
        for (var c = 0; c < steps; c++)
        {
            var norm = 0.0;
            for (var i = c; i < m; i++)
                norm += r[i, c] * r[i, c];
            norm = Math.Sqrt(norm);
            if (norm == 0)
                continue;
            var alpha = r[c, c] > 0 ? -norm : norm;
            var v = new double[m];
            v[c] = r[c, c] - alpha;
            for (var i = c + 1; i < m; i++)
                v[i] = r[i, c];
            var vv = 0.0;
            for (var i = c; i < m; i++)
                vv += v[i] * v[i];
            if (vv == 0)
                continue;
            for (var col = c; col < k; col++)
            {
                var dot = 0.0;
                for (var i = c; i < m; i++)
                    dot += v[i] * r[i, col];
                var f = 2 * dot / vv;
                for (var i = c; i < m; i++)
                    r[i, col] -= f * v[i];
            }
            var dq = 0.0;
            for (var i = c; i < m; i++)
                dq += v[i] * q[i];
            var fq = 2 * dq / vv;
            for (var i = c; i < m; i++)
                q[i] -= fq * v[i];
        }

        // Back substitution; a column dependent on the earlier ones (zero pivot) gets 0.
        var coef = new double[k];
        var maxDiag = 0.0;
        for (var c = 0; c < steps; c++)
            maxDiag = Math.Max(maxDiag, Math.Abs(r[c, c]));
        for (var c = steps - 1; c >= 0; c--)
        {
            var sum = q[c];
            for (var col = c + 1; col < k; col++)
                sum -= r[c, col] * coef[col];
            coef[c] = Math.Abs(r[c, c]) > 1e-12 * Math.Max(1, maxDiag) ? sum / r[c, c] : 0;
        }

        var full = new double[n];
        for (var c = 0; c < k; c++)
            full[columns[c]] = coef[c];
        return full;
    }
}
