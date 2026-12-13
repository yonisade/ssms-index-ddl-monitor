// Index DDL Monitor
// Copyright (C) 2026 Yoni Sade
// SPDX-License-Identifier: GPL-3.0-only
// Licensed under the GNU General Public License version 3, with additional terms
// under section 7; see LICENSE.txt and ADDITIONAL_TERMS.txt.

using System;
using System.ComponentModel.Design;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace IndexDDLMonitor
{
    internal static class ExtensionInfo
    {
        /// <summary>The extension version; keep in step with Identity/@Version in source.extension.vsixmanifest.</summary>
        public const string Version = "1.0";

        /// <summary>The extension's ID; keep in step with Identity/@Id in source.extension.vsixmanifest.</summary>
        public const string Id = "IndexDDLMonitor.9C9C0470-5B0A-4E0E-A334-A63258800678";

        public const string Author = "Yoni Sade";

        public const string AuthorUrl = "https://linkedin.com/in/yonisade";

        /// <summary>Release date of this version; keep in step with the README's release history.</summary>
        public const string ReleaseDate = "2026-12-13";
    }

    [PackageRegistration(UseManagedResourcesOnly = true, AllowsBackgroundLoading = true)]
    [InstalledProductRegistration("Index DDL Monitor", "Monitor active SQL Server index operations. Created by Yoni Sade.", ExtensionInfo.Version)]
    [ProvideMenuResource("Menus.ctmenu", 2)]
    [ProvideAutoLoad(UIContextGuids80.NoSolution, PackageAutoLoadFlags.BackgroundLoad)]
    // On first open (before the user moves it), dock the window across the top of the editors rather than floating.
    [ProvideToolWindow(typeof(IndexMonitorWindow), Style = VsDockStyle.Linked, Window = Microsoft.VisualStudio.VSConstants.WellKnownWindowReferences.DocumentWell, Orientation = ToolWindowOrientation.Top)]
    [Guid(PackageGuidString)]
    public sealed class IndexMonitorPackage : AsyncPackage
    {
        public const string PackageGuidString = "0D3E5D02-5570-445F-A490-45E462319748";
        private static readonly Guid CommandSetGuid = new Guid("87A6204C-9C3D-45BA-9F4F-4162C4E0E05F");
        private const int ShowIndexMonitorCommandId = 0x0100;

        protected override async Task InitializeAsync(CancellationToken cancellationToken, IProgress<ServiceProgressData> progress)
        {
            await JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);

            var commandService = await GetServiceAsync(typeof(IMenuCommandService)) as OleMenuCommandService;
            if (commandService == null)
            {
                throw new InvalidOperationException("The Visual Studio menu command service is unavailable.");
            }

            var command = new MenuCommand(
                (sender, args) => ShowToolWindow(),
                new CommandID(CommandSetGuid, ShowIndexMonitorCommandId));
            commandService.AddCommand(command);
        }

        private void ShowToolWindow()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var window = FindToolWindow(typeof(IndexMonitorWindow), 0, true);
            if (window?.Frame == null)
            {
                throw new InvalidOperationException("The index monitor tool window could not be created.");
            }

            ErrorHandler.ThrowOnFailure(((IVsWindowFrame)window.Frame).Show());
            WindowPlacement.DockFullWidthOnce(this, typeof(IndexMonitorWindow).GUID);
        }
    }
}
