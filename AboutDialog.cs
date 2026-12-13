// Index DDL Monitor
// Copyright (C) 2026 Yoni Sade
// SPDX-License-Identifier: GPL-3.0-only
// Licensed under the GNU General Public License version 3, with additional terms
// under section 7; see LICENSE.txt and ADDITIONAL_TERMS.txt.

using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Navigation;
using Microsoft.VisualStudio.PlatformUI;

namespace IndexDDLMonitor
{
    /// <summary>The About box: version, author (linked to their profile), credits and the no-warranty notice.</summary>
    internal sealed class AboutDialog : DialogWindow
    {
        public AboutDialog()
        {
            Title = "About Index DDL Monitor";
            SizeToContent = SizeToContent.WidthAndHeight;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            ShowInTaskbar = false;
            HasMinimizeButton = false;
            HasMaximizeButton = false;

            var panel = new StackPanel { Margin = new Thickness(20, 16, 20, 16), MaxWidth = 460 };

            var title = new StackPanel { Orientation = Orientation.Horizontal };
            title.Children.Add(new Image
            {
                Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/IndexDDLMonitor;component/Resources/IndexDDLMonitor48.png")),
                Width = 48,
                Height = 48,
                Margin = new Thickness(0, 0, 12, 0),
                SnapsToDevicePixels = true,
            });
            RenderOptions.SetBitmapScalingMode(title.Children[0], BitmapScalingMode.NearestNeighbor);
            title.Children.Add(new TextBlock
            {
                Text = "Index DDL Monitor",
                FontSize = 16,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            });
            panel.Children.Add(title);
            panel.Children.Add(Paragraph("Version " + ExtensionInfo.Version + " (released " + ExtensionInfo.ReleaseDate + ")", 4));

            var author = new TextBlock { Margin = new Thickness(0, 4, 0, 0) };
            author.Inlines.Add("Created by ");
            var link = new Hyperlink(new Run(ExtensionInfo.Author))
            {
                NavigateUri = new Uri(ExtensionInfo.AuthorUrl),
                ToolTip = ExtensionInfo.AuthorUrl,
            };
            link.RequestNavigate += OnRequestNavigate;
            author.Inlines.Add(link);
            panel.Children.Add(author);

            panel.Children.Add(Paragraph("Monitors index builds, rebuilds and reorganizes (CREATE INDEX, ALTER INDEX and ALTER TABLE) on every server connected in Object Explorer.", 14));
            panel.Children.Add(Paragraph("Developed with the help of Claude Code, Anthropic's AI coding assistant.", 10));
            panel.Children.Add(Paragraph("Read-only: it only queries SQL Server monitoring views and never changes data or settings.", 10));
            panel.Children.Add(Paragraph("Copyright (C) 2026 Yoni Sade. Free and open source software: you may share and modify it under the GNU General Public License version 3 (GPL-3.0) and its additional terms.", 4));
            panel.Children.Add(Paragraph("Provided \"as is\", without warranty of any kind. Use at your own risk.", 4));

            var documents = new TextBlock { Margin = new Thickness(0, 10, 0, 0) };
            documents.Inlines.Add(FileLink("README", "README.md"));
            documents.Inlines.Add("    ");
            documents.Inlines.Add(FileLink("License", "LICENSE.txt"));
            documents.Inlines.Add("    ");
            documents.Inlines.Add(FileLink("Additional terms", "ADDITIONAL_TERMS.txt"));
            panel.Children.Add(documents);

            var uninstall = new Button
            {
                Content = "Uninstall...",
                MinWidth = 80,
                Padding = new Thickness(8, 2, 8, 2),
                ToolTip = "Remove Index DDL Monitor from SSMS",
            };
            uninstall.Click += OnUninstallClicked;

            var ok = new Button
            {
                Content = "OK",
                MinWidth = 80,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(8, 0, 0, 0),
                IsDefault = true,
                IsCancel = true,
            };
            ok.Click += (s, e) => Close();

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 18, 0, 0),
            };
            buttons.Children.Add(uninstall);
            buttons.Children.Add(ok);
            panel.Children.Add(buttons);

            Content = panel;
        }

        /// <summary>
        /// Hands the uninstall to SSMS's own VSIX Installer (SSMS 22 has no extension manager). The installer asks
        /// to close SSMS and removes the extension once it has.
        /// </summary>
        private void OnUninstallClicked(object sender, RoutedEventArgs e)
        {
            var installer = Path.Combine(
                Path.GetDirectoryName(Process.GetCurrentProcess().MainModule.FileName) ?? string.Empty,
                "VSIXInstaller.exe");
            var arguments = "/uninstall:" + ExtensionInfo.Id;

            if (!File.Exists(installer))
            {
                MessageBox.Show(
                    "Could not find the VSIX Installer next to SSMS. To uninstall, close SSMS and run:\n\n" +
                    "VSIXInstaller.exe " + arguments,
                    "Index DDL Monitor");
                return;
            }

            var answer = MessageBox.Show(
                "Uninstall Index DDL Monitor?\n\nThe VSIX Installer will open. It asks you to close SSMS, then removes the extension.",
                "Uninstall Index DDL Monitor",
                MessageBoxButton.OKCancel,
                MessageBoxImage.Question,
                MessageBoxResult.Cancel);
            if (answer != MessageBoxResult.OK)
            {
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo(installer, arguments) { UseShellExecute = false });
                Close();
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not start the VSIX Installer: " + ex.Message, "Index DDL Monitor");
            }
        }

        private static TextBlock Paragraph(string text, double topMargin)
        {
            return new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, topMargin, 0, 0),
            };
        }

        private Hyperlink FileLink(string text, string fileName)
        {
            var link = new Hyperlink(new Run(text)) { ToolTip = "View " + fileName };
            link.Click += (s, e) => ShowFile(text, fileName);
            return link;
        }

        /// <summary>Shows a file shipped in the extension's install folder in a read-only text window.</summary>
        private void ShowFile(string title, string fileName)
        {
            var path = Path.Combine(Path.GetDirectoryName(typeof(AboutDialog).Assembly.Location) ?? string.Empty, fileName);
            string text;
            try
            {
                // The README is written for GitHub; drop HTML image tags, which are noise as plain text.
                text = System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), @"<img\b[^>]*>\s*", string.Empty);
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not read " + path + ": " + ex.Message, "Index DDL Monitor");
                return;
            }

            var box = new TextBox
            {
                Text = text,
                IsReadOnly = true,
                TextWrapping = TextWrapping.Wrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                FontFamily = new FontFamily("Consolas"),
                FontSize = 12,
                Padding = new Thickness(6),
                BorderThickness = new Thickness(0),
            };

            var close = new Button
            {
                Content = "Close",
                MinWidth = 80,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(0, 10, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Right,
                IsDefault = true,
                IsCancel = true,
            };

            var layout = new DockPanel { Margin = new Thickness(12) };
            DockPanel.SetDock(close, Dock.Bottom);
            layout.Children.Add(close);
            layout.Children.Add(box);

            var viewer = new DialogWindow
            {
                Title = "Index DDL Monitor - " + title,
                Width = 760,
                Height = 560,
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
                HasMinimizeButton = false,
                Content = layout,
            };
            close.Click += (s, e) => viewer.Close();
            viewer.ShowModal();
        }

        private static void OnRequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show("Could not open " + e.Uri.AbsoluteUri + ": " + ex.Message, "Index DDL Monitor");
            }

            e.Handled = true;
        }
    }
}
