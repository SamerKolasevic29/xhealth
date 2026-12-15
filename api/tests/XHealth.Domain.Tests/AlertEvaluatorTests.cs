using XHealth.Domain.Alerting;
using XHealth.Domain.Aletring;
using Xunit;

namespace XHealth.Domain.Tests;

public sealed class AlertEvaluatorTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly EffectiveRule Rule = new(MetricKind.Cpu, 85, 3, 5, 1800, true);

    [Fact]
    public void Evaluate_AppliesBreachCountAndHysteresis()
    {
        var state = AlertState.Initial(Guid.NewGuid(), MetricKind.Cpu);
        var transitions = new List<AlertTransition>();
        double[] values = [80, 86, 87, 88, 84, 82, 79];

        for (var index = 0; index < values.Length; index++)
        {
            var result = AlertEvaluator.Evaluate(state, values[index], Start.AddMinutes(index), Rule);
            state = result.NextState;
            if (result.Transition is not null)
            {
                transitions.Add(result.Transition);
            }

            if (index < 3)
            {
                Assert.Equal(AlertStatus.Ok, state.Status);
            }
            else if (index < 6)
            {
                Assert.Equal(AlertStatus.Firing, state.Status);
            }
        }

        Assert.Collection(
            transitions,
            opened => Assert.Equal(88, Assert.IsType<AlertTransition.Opened>(opened).Value),
            resolved => Assert.Equal(79, Assert.IsType<AlertTransition.Resolved>(resolved).Value));
        Assert.Equal(AlertStatus.Ok, state.Status);
        Assert.Equal(0, state.BreachCount);
        Assert.Null(state.AlertId);
    }

    [Fact]
    public void Evaluate_NullValueLeavesStateUnchanged()
    {
        var state = AlertState.Initial(Guid.NewGuid(), MetricKind.Cpu) with
        {
            BreachCount = 2,
            LastTs = Start
        };

        var result = AlertEvaluator.Evaluate(state, null, Start.AddMinutes(1), Rule);

        Assert.Same(state, result.NextState);
        Assert.Null(result.Transition);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public void Evaluate_IgnoresOutOfOrderOrRepeatedTimestamps(int minuteOffset)
    {
        var state = AlertState.Initial(Guid.NewGuid(), MetricKind.Cpu) with
        {
            BreachCount = 1,
            LastTs = Start
        };

        var result = AlertEvaluator.Evaluate(state, 90, Start.AddMinutes(minuteOffset), Rule);

        Assert.Same(state, result.NextState);
        Assert.Null(result.Transition);
    }

    [Fact]
    public void Evaluate_DisabledRuleLeavesStateUnchanged()
    {
        var state = AlertState.Initial(Guid.NewGuid(), MetricKind.Cpu);
        var disabledRule = Rule with { Enabled = false };

        var result = AlertEvaluator.Evaluate(state, 100, Start, disabledRule);

        Assert.Same(state, result.NextState);
        Assert.Null(result.Transition);
    }
}
