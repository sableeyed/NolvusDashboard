using Avalonia.Controls;
using Avalonia.Interactivity;
using Nolvus.Core.Enums;
using Nolvus.Core.Frames;
using Nolvus.Core.Interfaces;
using Nolvus.Core.Services;
using Nolvus.Package.Mods;
using Nolvus.Dashboard.Controls;
using Nolvus.Dashboard.Frames.Installer;
using Nolvus.Dashboard.Frames.Instance;
using Vcc.Nolvus.Api.Installer.Services;
using Vcc.Nolvus.Api.Installer.Library;

namespace Nolvus.Dashboard.Frames.Manager.Variant.v6
{
    public partial class VariantManagerFrame : DashboardFrame
    {
        private INolvusOptionDTO SelectedOption
        {
            get
            {
                return (DrpDwnLstVariant.SelectedItem as INolvusOptionDTO)!;
            }
        }

        private INolvusOption CurrentOption
        {
            get
            {
                return ServiceSingleton.Instances.WorkingInstance.OptionsManager.GetOption(SelectedOption.Name);
            }
        }

        public VariantManagerFrame(IDashboard Dashboard, FrameParameters Params) : base(Dashboard, Params)
        {
            InitializeComponent();

            ServiceSingleton.Dashboard.Title("Nolvus Dashboard - [Variant Manager]");
            ServiceSingleton.Dashboard.Info("Select the variant to change");
        }

        protected override async Task OnLoadedAsync()
        {
            var Instance = ServiceSingleton.Instances.WorkingInstance;

            LblCurrentVariant.Text = Instance.SettingsManager.Variant;

            var Variants = await ApiManager.Service.Installer.GetNolvusVariants(Instance.Id);

            DrpDwnLstVariant.ItemsSource = Variants;

            DrpDwnLstVariant.SelectedIndex = 0;
        }

        private async void DoChangeVariant(string CurrentVariant, string NewVariant)
        {
            try
            {
                var Instance = ServiceSingleton.Instances.WorkingInstance;

                var ModsToUpdate = await ServiceSingleton.VariantManager.PrepareModsToUpdate("Variant", CurrentVariant, NewVariant);

                if (ModsToUpdate.Count > 0)
                {
                    Instance.StatusManager.AddField("OldVariant", CurrentVariant);
                    Instance.StatusManager.AddField("NewVariant", NewVariant);

                    Instance.SettingsManager.Variant = NewVariant;

                    ServiceSingleton.Logger.Log("New game required, about to backup game save files");

                    await Instance.BackupGameSaveFiles((p) =>
                    {
                        ServiceSingleton.Dashboard.Status(string.Format("Backing up game save files ({0}%)...", p));
                        ServiceSingleton.Dashboard.Progress(p);
                    });

                    ServiceSingleton.Dashboard.NoStatus();
                    ServiceSingleton.Dashboard.ProgressCompleted();

                    await Instance.OptionsManager.SynchronizeOptions(Instance);

                    ServiceSingleton.Instances.PrepareInstanceForVariant();

                    await ServiceSingleton.Dashboard.LoadFrameAsync<InstallFrame>(new FrameParameters(new FrameParameter() { Key = "ModsToInstall", Value = ModsToUpdate.Cast<IInstallableElement>().ToList() }));
                }
                else
                {
                    var owner = TopLevel.GetTopLevel(this) as Window;
                    await NolvusMessageBox.Show(owner!, "Error", "Unable to process: 0 mods returned!", MessageBoxType.Error);
                }
            }
            catch (Exception ex)
            {
                await ServiceSingleton.Dashboard.Error("Error during variant change initialization", ex.Message, ex.StackTrace!);
            }
        }

        private void BtnCancel_Click(object? sender, RoutedEventArgs e)
        {
            ServiceSingleton.Instances.UnloadWorkingIntance();
            ServiceSingleton.Dashboard.LoadFrame<InstancesFrame>();
        }

        private async void BtnChange_Click(object? sender, RoutedEventArgs e)
        {
            var owner = TopLevel.GetTopLevel(this) as Window;

            if (!ModOrganizer.IsRunning)
            {
                BtnChange.Content = "Running...";

                var CurrentVariant = ServiceSingleton.Instances.WorkingInstance.SettingsManager.Variant;
                var NewVariant = (DrpDwnLstVariant.SelectedItem as INolvusVariantDTO)!.Name;

                if (CurrentVariant == NewVariant)
                {
                    await NolvusMessageBox.Show(owner!, "Error", string.Format("You selected the same variant ({0}). Unable to process!", NewVariant), MessageBoxType.Error);
                }
                else
                {
                    try
                    {
                        if (await NolvusMessageBox.ShowConfirmation(owner!, "Confirmation", string.Format("You are about to change the variant from {0} to {1}.\n\nWarning!!!\n\nThis will require a new game.\n\nIf you customized the list, all added mods will be placed at the end of the loadorder and left unchecked.\n\nAre you sure you want to continue?", CurrentVariant, NewVariant)) == true)
                        {
                            DisableButtons();
                            ServiceSingleton.Dashboard.DisableSettings();

                            DoChangeVariant(CurrentVariant, NewVariant);
                        }
                    }
                    finally
                    {
                        EnableButtons();
                        BtnChange.Content = "Change";
                        ServiceSingleton.Dashboard.EnableSettings();
                        ServiceSingleton.Dashboard.NoStatus();
                        ServiceSingleton.Dashboard.ProgressCompleted();
                    }
                }
            }
            else
            {
                await NolvusMessageBox.Show(owner!, "Mod Organizer 2", "An instance of Mod Organizer 2 is running! Please close it first.", MessageBoxType.Error);
            }
        }
    }
}
