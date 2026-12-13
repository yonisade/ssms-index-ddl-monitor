// Index DDL Monitor
// Copyright (C) 2026 Yoni Sade
// SPDX-License-Identifier: GPL-3.0-only
// Licensed under the GNU General Public License version 3, with additional terms
// under section 7; see LICENSE.txt and ADDITIONAL_TERMS.txt.

using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.Shell;

namespace IndexDDLMonitor
{
    [Guid("97CA7D42-393A-49D4-A386-93CFC9A5E643")]
    public sealed class IndexMonitorWindow : ToolWindowPane
    {
        public IndexMonitorWindow() : base(null)
        {
            Caption = "Index DDL Monitor v" + ExtensionInfo.Version;
            Content = new IndexMonitorWindowControl();
        }
    }
}
