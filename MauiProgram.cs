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
        
        // Real-time engine
        builder.Services.AddSingleton<IRealTimeTripEngine2, RealTimeTripEngine2>();
        builder.Services.AddSingleton<IEcdMudCapCalculatorService, EcdMudCapCalculatorService>();

        
        builder.Services.AddSingleton<ProjectViewModel>();

        // -----------------------------
        // ViewModels (transient)
        // -----------------------------
        builder.Services.AddSingleton<SurveysViewModel>(sp =>
            new SurveysViewModel(
                sp.GetRequiredService<ITrajectoryService>(),
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddSingleton<DrillStringViewModel>(sp =>
            new DrillStringViewModel(
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddSingleton<AnnulusViewModel>(sp =>
            new AnnulusViewModel(
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddSingleton<WindowViewModel>(sp =>
            new WindowViewModel(sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddSingleton<TripPlanViewModel>(sp =>
            new TripPlanViewModel(
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<DefaultsService>(),
                sp.GetRequiredService<TrajectoryService>()));

        builder.Services.AddSingleton<SimulationViewModel>(sp =>
            new SimulationViewModel(
                sp.GetRequiredService<INumericalTripModelService>(),
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<TrajectoryService>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddSingleton<InstructionsViewModel>(sp =>
            new InstructionsViewModel(
                sp.GetRequiredService<IInstructionBuilderService>(),
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<INumericalTripModelService>()));
        
        builder.Services.AddSingleton<SwabViewModel>(sp => 
            new SwabViewModel(
            sp.GetRequiredService<ISwabEstimatorService>(),
            sp.GetRequiredService<ITrajectoryService>(),
            sp.GetRequiredService<ProjectState>(),
            sp.GetRequiredService<DefaultsService>()));
        
        builder.Services.AddSingleton<TripStepBuilderViewModel>(sp =>
            new TripStepBuilderViewModel(
                sp.GetRequiredService<IRealTimeTripEngine2>(),
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<TrajectoryService>(),
                sp.GetRequiredService<DefaultsService>()));

        builder.Services.AddTransient<EcdMudCapViewModel>(sp =>
            new EcdMudCapViewModel(
                sp.GetRequiredService<ProjectState>(),
                sp.GetRequiredService<IEcdMudCapCalculatorService>(),
                sp.GetRequiredService<DefaultsService>(),
                sp.GetRequiredService<ITrajectoryService>()// optional per your ctor
                // IMessenger is optional; VM defaults to WeakReferenceMessenger.Default
            ));

        // -----------------------------
        // Pages (transient)
        // -----------------------------
        builder.Services.AddSingleton<SurveysPage>();
        builder.Services.AddSingleton<DrillStringPage>();
        builder.Services.AddSingleton<AnnulusPage>();
        builder.Services.AddSingleton<WindowPage>();
        builder.Services.AddSingleton<SwabPage>();
        builder.Services.AddSingleton<TripPlanPage>();
        builder.Services.AddSingleton<SimulationPage>();
        builder.Services.AddSingleton<RealTimePage>();
        builder.Services.AddSingleton<InstructionsPage>();
        builder.Services.AddTransient<EcdMudCapPage>();

        

        
        var app = builder.Build();
        // Now seed defaults using the SAME container the app will use
        using (var scope = app.Services.CreateScope())
        {
            _ = scope.ServiceProvider.GetRequiredService<ProjectViewModel>();
            var defaults = scope.ServiceProvider.GetRequiredService<DefaultsService>();
            var state    = scope.ServiceProvider.GetRequiredService<ProjectState>();
            defaults.Apply(state);
        }
        
        return app;
    }
}