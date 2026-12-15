using System.ComponentModel.DataAnnotations;
using XHealth.Domain.Aletring;

namespace XHealth.Domain.Alerting;

public static class AlertEvaluator
{
    public static (AlertState NextState, AlertTransition Transition) Evaluate(
        AlertState state,
        double? value,
        DateTimeOffset ts,
        EffectiveRule rule
    )
    {
        // skip the rule if not active, if theres no value (e.g first CPU tick)
        // or the sample is older/equal to last evaluated sample
        if (!rule.Enabled || value is null  || (state.LastTs is not null && ts <= state.LastTs))
        {
            return (state, null);
        }

        double current = value.Value;

        if (state.Status == AlertStatus.Ok)
        {
            if (current >= rule.Treshold)
            {
                int nextBreach = state.BreachCount + 1;
                if (nextBreach >= rule.ConsecutiveSamples)
                {
                    var firingState = state with
                    {
                        Status =AlertStatus.Firing,
                        BreachCount = 0,
                        LastTs = ts
                    };
                    return (firingState, new AlertTransition.Opened(current, rule.Treshold, ts));
                }
                return (state with {BreachCount = nextBreach, LastTs = ts}, null);
            }
            return (state with {BreachCount = 0, LastTs = ts}, null);
        }

        // state.Status == AlertStatus.Firing
        // note: while is firing state, persistance layer updates peak_value = GREATEST(peak_value, current) on opened alert
        double clearLevel = rule.Treshold - rule.Hysteresis;
        if ( current < clearLevel)
        {
            var resolvedState = state with
            {
                Status = AlertStatus.Ok,
                BreachCount = 0,
                AlertId = null,
                LastTs = ts
            };
            return (resolvedState, new AlertTransition.Resolved(current, ts));
        }
        return (state with { LastTs = ts }, null);
    }
}