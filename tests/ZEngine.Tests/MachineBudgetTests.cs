using ZEngine.Core;

namespace ZEngine.Tests;

public sealed class MachineBudgetTests
{
    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 1)]
    [InlineData(3, 1)]
    [InlineData(4, 2)]
    [InlineData(12, 10)]
    [InlineData(32, 30)]
    public void WorkersLeaveTwoCores(int logicalCores, int workers) => Assert.Equal(workers, MachineBudget.WorkersFor(logicalCores));

    [Theory]
    [InlineData(null, 10)]
    [InlineData("3", 3)]
    [InlineData("12", 12)]
    [InlineData("0", 10)]
    [InlineData("999", 10)]
    [InlineData("abc", 10)]
    [InlineData(" 4", 10)]
    [InlineData("-2", 10)]
    public void OverrideAppliesOnlyWhenInRange(string? overrideText, int workers)
    {
        var budget = MachineBudget.Resolve(12, overrideText);
        Assert.Equal(12, budget.LogicalCores);
        Assert.Equal(workers, budget.WorkerThreads);
    }

    [Fact]
    public void DetectGivesAtLeastOneWorker() => Assert.True(MachineBudget.Detect().WorkerThreads >= 1);
}
