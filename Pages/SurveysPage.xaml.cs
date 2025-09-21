using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using JoshWellControl.ViewModels;
using Microsoft.Maui.Controls;

namespace JoshWellControl.Pages;

public partial class SurveysPage : ContentPage
{
	public SurveysPage()
	{
		InitializeComponent();
	}
	
	// This page expects DI to inject the VM
	public SurveysPage(SurveysViewModel vm)
	{
		InitializeComponent();
		this.BindingContext = vm;
	}
}