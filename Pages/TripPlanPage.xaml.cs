using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Pages;

public partial class TripPlanPage : ContentPage
{
	public TripPlanPage()
	{
		InitializeComponent();
	}
	
	public TripPlanPage(AllViewModels.TripPlanViewModel vm)
	{
		InitializeComponent();
		BindingContext = vm;
	}
}