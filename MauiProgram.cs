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
            .ConfigureFonts(fonts =>
            {
                fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
                fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
            });

        // -----------------------------
        // Shared state (single source of truth)
        // -----------------------------
        builder.Services.AddSingleton<ProjectState>();

        // -----------------------------
        // Core domain services
        // -----------------------------
        builder.Services.AddSingleton<ITrajectoryService, TrajectoryService>();
        builder.Services.AddSingleton<ISwabEstimatorService, SwabEstimatorService>();
        builder.Services.AddSingleton<INumericalTripModelService, NumericalTripModelService>();
        builder.Services.AddSingleton<IInstructionBuilderService, InstructionBuilderService>();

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
                sp.GetRequiredService<ProjectState>()));

        builder.Services.AddTransient<AllViewModels.DrillStringViewModel>(sp =>
            new AllViewModels.DrillStringViewModel(sp.GetRequiredService<ProjectState>()));

        builder.Services.AddTransient<AllViewModels.AnnulusViewModel>(sp =>
            new AllViewModels.AnnulusViewModel(sp.GetRequiredService<ProjectState>()));

        builder.Services.AddTransient<AllViewModels.WindowViewModel>(sp =>
            new AllViewModels.WindowViewModel(sp.GetRequiredService<ProjectState>()));

        builder.Services.AddTransient<AllViewModels.TripPlanViewModel>(sp =>
            new AllViewModels.TripPlanViewModel(sp.GetRequiredService<ProjectState>()));

        builder.Services.AddTransient<AllViewModels.SwabViewModel>(sp =>
            new AllViewModels.SwabViewModel(
                sp.GetRequiredService<ISwabEstimatorService>(),
                sp.GetRequiredService<IGeometryService>(),
                sp.GetRequiredService<ITrajectoryService>(),
                sp.GetRequiredService<ProjectState>()));

        builder.Services.AddTransient<SimulationViewModel>(sp =>
            new SimulationViewModel(
                sp.GetRequiredService<INumericalTripModelService>(),
                sp.GetRequiredService<ProjectState>()));

        builder.Services.AddTransient<AllViewModels.InstructionsViewModel>(sp =>
            new AllViewModels.InstructionsViewModel(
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

        return builder.Build();
    }
}