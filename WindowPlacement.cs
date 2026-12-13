// Index DDL Monitor
// Copyright (C) 2026 Yoni Sade
// SPDX-License-Identifier: GPL-3.0-only
// Licensed under the GNU General Public License version 3, with additional terms
// under section 7; see LICENSE.txt and ADDITIONAL_TERMS.txt.

using System;
using System.Linq;
using System.Windows.Threading;
using Microsoft.VisualStudio.PlatformUI.Shell;
using Microsoft.VisualStudio.Settings;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Settings;

namespace IndexDDLMonitor
{
    /// <summary>
    /// Docks the monitor across the full width of the SSMS window, above Object Explorer and the editors, the first
    /// time it opens. ProvideToolWindow can only place a tool window against the editor area or another tool window, so
    /// this asks SSMS's window manager to dock it at the main window's top edge instead. It runs once per SSMS profile:
    /// wherever the user moves the window afterwards, SSMS remembers and this never moves it again.
    /// </summary>
    internal static class WindowPlacement
    {
        private const string SettingsCollection = "IndexDDLMonitor";
        private const string PlacedProperty = "FullWidthDockApplied";

        public static void DockFullWidthOnce(IServiceProvider serviceProvider, Guid toolWindowGuid)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            WritableSettingsStore store;
            try
            {
                store = new ShellSettingsManager(serviceProvider).GetWritableSettingsStore(SettingsScope.UserSettings);
                if (store.CollectionExists(SettingsCollection) && store.GetBoolean(SettingsCollection, PlacedProperty, false))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                Log("could not read the placement setting: " + ex.Message);
                return;
            }

            // Wait until the frame's Show has been laid out, so the window manager has the view in its tree.
            Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
            {
                try
                {
                    if (DockAtTopEdge(toolWindowGuid))
                    {
                        store.CreateCollection(SettingsCollection);
                        store.SetBoolean(SettingsCollection, PlacedProperty, true);
                    }
                }
                catch (Exception ex)
                {
                    // Placement is cosmetic: leave the window where SSMS put it.
                    Log("could not dock the window full width: " + ex.Message);
                }
            }));
        }

        private static bool DockAtTopEdge(Guid toolWindowGuid)
        {
            var profile = ViewManager.Instance?.WindowProfile;
            if (profile == null)
            {
                Log("no window profile");
                return false;
            }

            var id = toolWindowGuid.ToString("D");
            var view = profile.Find<View>(v => v.Name != null && v.Name.IndexOf(id, StringComparison.OrdinalIgnoreCase) >= 0);
            // The main window's DockRoot only accepts groups, so dock beside its outermost group, which holds Object
            // Explorer and the editors: docking that group's top edge spans the whole window.
            var dockRoot = profile.Find<MainSite>()?.Find<DockRoot>(true);
            var target = dockRoot?.Children.FirstOrDefault(c => c.IsVisible) ?? dockRoot?.Children.FirstOrDefault();
            if (view == null || target == null)
            {
                Log("view or dock root not found; views: " +
                    string.Join(", ", profile.FindAll<View>().Select(v => v.Name).Take(40)));
                return false;
            }

            var originalParent = view.Parent;
            try
            {
                DockOperations.Dock(target, view, DockDirection.Top);
            }
            catch
            {
                // A move that fails halfway can leave the window detached, where SSMS never draws it: put it back.
                if (view.Parent == null && originalParent != null)
                {
                    DockOperations.Dock(originalParent, view, DockDirection.Fill);
                }

                throw;
            }

            return true;
        }

        private static void Log(string message)
        {
            ActivityLog.TryLogWarning("IndexDDLMonitor", "Window placement: " + message);
        }
    }
}
