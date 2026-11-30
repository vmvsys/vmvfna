using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FieldNetworkAssistant.App.Services;
using FieldNetworkAssistant.Core;
using FieldNetworkAssistant.Core.Localization;
using FieldNetworkAssistant.Core.Sites;
using FieldNetworkAssistant.Reports;

namespace FieldNetworkAssistant.App.ViewModels;

// One file with everything, to move to another computer or to keep as a spare.
public sealed partial class SitesViewModel
{
    [ObservableProperty]
    private bool _isBackingUp;

    [RelayCommand]
    private async Task BackUpAsync()
    {
        if (IsBackingUp)
        {
            return;
        }

        // The backup holds what is saved.
        if (_main.HasUnsavedChanges)
        {
            var answer = await _ui.AskAsync(
                L.T("Back up everything"),
                L.T("The open profile has changes that are not saved; a backup holds only what is saved. Save the profile first?"),
                L.T("Save first"),
                L.T("Back up without them"));
            if (answer == DialogAnswer.Cancel || (answer == DialogAnswer.Yes && !await _main.SaveProfileAsync()))
            {
                return;
            }
        }

        var name = $"{BuildInfo.ProductName}-backup-{DateTime.Now:yyyyMMdd-HHmm}.zip";
        if (await _ui.PickSaveFileAsync(L.T("Back up everything"), name, L.T("Backup file"), "zip") is not { } path)
        {
            return;
        }

        IsBackingUp = true;
        try
        {
            Info(L.T("Writing the backup..."));
            var progress = new Progress<int>(percent => Info(L.F("Writing the backup... {0} %", percent)));
            var error = await Task.Run(() => ProgramBackup.Create(_services.DataDirectory, path, BuildInfo.Display, _services.Log, progress));
            if (error is null)
            {
                Info(L.F("Backup written to {0}. It holds all profiles with their notes and files, and the settings. Stored passwords are not in it.", path));
            }
            else
            {
                Fail(error);
            }
        }
        finally
        {
            IsBackingUp = false;
        }
    }

    [RelayCommand]
    private async Task RestoreAsync()
    {
        if (IsBackingUp || await _ui.PickOpenFileAsync(L.T("Restore from a backup"), L.T("Backup file"), "zip") is not { } path)
        {
            return;
        }

        var (manifest, problem) = ProgramBackup.Inspect(path);
        if (manifest is null)
        {
            Fail(problem);
            return;
        }

        if (!await _ui.ConfirmAsync(
                L.T("Restore from a backup"),
                L.F("The backup of {0} holds {1} profile(s). It replaces the profiles and settings of this computer. The present ones are moved to a folder 'Before restore' in the data folder. Unsaved work is given up, running activities are stopped and the program closes; start it again afterwards. Stored passwords are not part of a backup.", ReportBuilder.Time(manifest.Created), manifest.Profiles),
                L.T("Restore")))
        {
            return;
        }

        if (!await _main.StopActivitiesAsync())
        {
            Fail(L.T("The added addresses could not be removed; nothing was restored."));
            return;
        }

        IsBackingUp = true;
        try
        {
            Info(L.T("Restoring..."));
            var progress = new Progress<int>(percent => Info(L.F("Restoring... {0} %", percent)));
            var (previous, error) = await Task.Run(() => ProgramBackup.Restore(_services.DataDirectory, path, _services.Log, progress));
            if (previous is null)
            {
                Fail(error);
                return;
            }

            // Nothing held in memory may be written over the restored data.
            _services.DataReplaced = true;
            await _ui.ConfirmAsync(L.T("Restore from a backup"), L.F("Restored. The previous data is in {0}. The program closes now; start it again.", previous), L.T("Close the program"));
            _ui.CloseApplication();
        }
        finally
        {
            IsBackingUp = false;
        }
    }
}
