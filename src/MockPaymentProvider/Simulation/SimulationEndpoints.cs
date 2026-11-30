namespace MockPaymentProvider.Simulation;

public sealed record SimulationView(SimulationSettings Settings, SimulationStats Stats);

internal static class SimulationEndpoints
{
    public static void MapSimulation(this IEndpointRouteBuilder app)
    {
        var simulation = app.MapGroup("/simulation").WithTags("Simulation");

        simulation.MapGet("/settings", (SimulationState state) => new SimulationView(state.Settings, state.Stats));

        simulation.MapPut("/settings", (SimulationSettings settings, SimulationState state) =>
        {
            var errors = settings.Validate();
            if (errors.Count > 0)
            {
                return Results.ValidationProblem(errors);
            }

            state.Update(settings);
            return Results.Ok(new SimulationView(state.Settings, state.Stats));
        });

        simulation.MapPost("/reset", (SimulationState state) =>
        {
            state.Reset();
            return Results.Ok(new SimulationView(state.Settings, state.Stats));
        });
    }
}
