using CommunityToolkit.Maui;
using Microsoft.Maui;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.Controls.Hosting;
using Microsoft.Extensions.DependencyInjection;

using JoshWellControl.Models;
using JoshWellControl.Services;
using JoshWellControl.ViewModels;
using JoshWellControl.Pages;

namespace JoshWellControl;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();

        builder
            .UseMauiApp<App>()
            .UseMauiCommunityToolkit()
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

        // -----------------------------
        // Shared state (single source of truth)
        // -----------------------------
        builder.Services.AddSingleton<ProjectState>();
        builder.Services.AddSingleton<DefaultsService>();


        // -----------------------------
        // Core domain services
        // -----------------------------
        builder.Services.AddSingleton<TrajectoryService>();
        builder.Services.AddSingleton<ITrajectoryService>(sp => sp.GetRequiredService<TrajectoryService>());
        builder.Services.AddSingleton<ISwabEstimatorService, SwabEstimatorService>();
        builder.Services.AddSingleton<INumericalTripModelService, NumericalTripModelService>();
        builder.Services.AddSingleton<IInstructionBuilderService, InstructionBuilderService>();
        
        builder.Services.AddSingleton<ProjectViewModel>();

        // Geometry depends on current state → rebuild on each resolve
        builder.Services.AddTransient<IGeometryService>(sp =>
        {
            var state = sp.GetRequiredService<ProjectState>();
            return new GeometryService(state.DrillString, state.Annulus);
        });

        // -----------------------------
        // ViewModels (transient)
        // -----------------------------
        builder.Services.AddTransient<SurveysViewModel>(sp =>
            new SurveysViewModel(
                sp.GetRequiredService<ITrajectoryService>(),
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddTransient<DrillStringViewModel>(sp =>
            new DrillStringViewModel(
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddTransient<AnnulusViewModel>(sp =>
            new AnnulusViewModel(
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddTransient<WindowViewModel>(sp =>
            new WindowViewModel(sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddTransient<TripPlanViewModel>(sp =>
            new TripPlanViewModel(
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddTransient<SwabViewModel>(sp =>
            new SwabViewModel(
                sp.GetRequiredService<ISwabEstimatorService>(),
                sp.GetRequiredService<IGeometryService>(),
                sp.GetRequiredService<ITrajectoryService>(),
                sp.GetRequiredService<ProjectState>()));

        builder.Services.AddTransient<SimulationViewModel>(sp =>
            new SimulationViewModel(
                sp.GetRequiredService<INumericalTripModelService>(),
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<TrajectoryService>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddTransient<InstructionsViewModel>(sp =>
            new InstructionsViewModel(
                sp.GetRequiredService<IInstructionBuilderService>(),
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<INumericalTripModelService>()));

        // -----------------------------
        // Pages (transient)
        // -----------------------------
        builder.Services.AddTransient<SurveysPage>();
        builder.Services.AddTransient<DrillStringPage>();
        builder.Services.AddTransient<AnnulusPage>();
        builder.Services.AddTransient<WindowPage>();
        builder.Services.AddTransient<TripPlanPage>();
        builder.Services.AddTransient<SimulationPage>();
        builder.Services.AddTransient<InstructionsPage>();
        builder.Services.AddTransient<SwabPage>();

        
        var app = builder.Build();
        // Now seed defaults using the SAME container the app will use
        using (var scope = app.Services.CreateScope())
        {
            var defaults = scope.ServiceProvider.GetRequiredService<DefaultsService>();
            var state    = scope.ServiceProvider.GetRequiredService<ProjectState>();
            defaults.Apply(state);
        }
        
        return app;
    }
}