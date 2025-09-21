using System;
using System.Threading.Tasks;
using Microsoft.Maui.Controls;

namespace JoshWellControl;

public partial class App : Application
{
	public App()
	{
		InitializeComponent();

		AppDomain.CurrentDomain.UnhandledException += (s, e) =>
			System.Diagnostics.Debug.WriteLine($"UNHANDLED: {e.ExceptionObject}");

		TaskScheduler.UnobservedTaskException += (s, e) =>
		{
			System.Diagnostics.Debug.WriteLine($"UNOBSERVED: {e.Exception}");
			e.SetObserved();
		};

		MainPage = new AppShell();
	}
}