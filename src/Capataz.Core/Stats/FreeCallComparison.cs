namespace Capataz.Core.Stats;

public static class FreeCallComparison
{
    public static double? SavingsPercent(long priorCalls, int priorApproved, long currentCalls, int currentApproved)
    {
        if (priorCalls <= 0 || priorApproved <= 0 || currentApproved <= 0 || currentCalls < 0)
            return null;
        return 100d * (1d - ((double)currentCalls / currentApproved) / ((double)priorCalls / priorApproved));
    }
}
