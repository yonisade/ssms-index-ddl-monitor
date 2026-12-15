// Index DDL Monitor
// Copyright (C) 2026 Yoni Sade
// SPDX-License-Identifier: GPL-3.0-only
// Licensed under the GNU General Public License version 3, with additional terms
// under section 7; see LICENSE.txt and ADDITIONAL_TERMS.txt.

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.SqlServer.Management.Common;
using Microsoft.SqlServer.Management.UI.VSIntegration.ObjectExplorer;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using WinForms = System.Windows.Forms;

namespace IndexDDLMonitor
{
    public partial class IndexMonitorWindowControl : UserControl
    {
        private const string ApplicationName = "SSMS Index DDL Monitor";

        // One row per index build. Query profiles hold one row per thread per plan operator, so they are
        // aggregated per node_id. Steps are counted leaf first (highest node_id first); the current step is
        // the deepest operator that has not closed yet. Progress comes from the deepest operator (the scan),
        // and, when the plan sorts, half from the scan and half from the sort's output.
        private const string MonitoringQuery = @"
SELECT
    r.session_id AS SPID,
    DB_NAME(r.database_id) AS DatabaseName,
    s.login_name AS LoginName,
    s.host_name AS HostName,
    s.program_name AS ProgramName,
    leaf.node_id AS LeafNode,
    COALESCE(cur.physical_operator_name, leaf.physical_operator_name) AS CurrentStep,
    CASE WHEN cur.node_id IS NULL THEN NULL ELSE pos.step_number END AS StepNumber,
    steps.step_count AS StepCount,
    leaf.row_count AS RowsProcessed,
    leaf.estimate_row_count AS EstimatedTotalRows,
    -- A plan with a Sort works in two halves: the scan reads every row into the sort, then the sort hands them in
    -- order to the index insert (whose own row count stays 0). Count each half as 50% so a finished scan doesn't
    -- show 100% while the sort and the write are still ahead.
    CASE
        WHEN leaf.estimate_row_count > 0 AND srt.estimate_row_count > 0 AND srt.node_id <> leaf.node_id
            THEN 50.0 * (
                CASE WHEN leaf.row_count >= leaf.estimate_row_count THEN 1.0 ELSE CONVERT(float, leaf.row_count) / leaf.estimate_row_count END
              + CASE WHEN srt.row_count >= srt.estimate_row_count THEN 1.0 ELSE CONVERT(float, srt.row_count) / srt.estimate_row_count END)
        WHEN leaf.estimate_row_count > 0
            THEN CONVERT(float, leaf.row_count) * 100.0 / leaf.estimate_row_count
        ELSE r.percent_complete
    END AS PercentComplete,
    r.start_time AS StartTime,
    r.total_elapsed_time AS ElapsedTime,
    r.estimated_completion_time AS EstimatedRemainingTime,
    r.blocking_session_id AS BlockedBy,
    r.wait_type AS WaitType,
    r.wait_time AS WaitTimeMs,
    STUFF((
        SELECT ', ' + CONVERT(varchar(10), b.session_id)
        FROM sys.dm_exec_requests AS b
        WHERE b.blocking_session_id = r.session_id
        ORDER BY b.session_id
        FOR XML PATH('')), 1, 2, '') AS BlockedSessions,
    r.dop AS Dop,
    (
        SELECT SUM(dt.database_transaction_log_bytes_used)
        FROM sys.dm_tran_session_transactions AS st
        JOIN sys.dm_tran_database_transactions AS dt
            ON dt.transaction_id = st.transaction_id
        WHERE st.session_id = r.session_id
          AND dt.database_id = r.database_id
    ) AS LogBytesUsed,
    stmt.statement_text AS RunningStatement
FROM sys.dm_exec_requests AS r
LEFT JOIN sys.dm_exec_sessions AS s
    ON s.session_id = r.session_id
OUTER APPLY sys.dm_exec_sql_text(r.sql_handle) AS sqlText
CROSS APPLY
(
    SELECT statement_text = COALESCE(NULLIF(SUBSTRING(
        sqlText.text,
        r.statement_start_offset / 2 + 1,
        (CASE WHEN r.statement_end_offset = -1 THEN DATALENGTH(sqlText.text) ELSE r.statement_end_offset END
            - r.statement_start_offset) / 2 + 1), N''), sqlText.text)
) AS stmt
OUTER APPLY
(
    SELECT TOP (1)
        p.node_id,
        MAX(p.physical_operator_name) AS physical_operator_name,
        SUM(p.row_count) AS row_count,
        SUM(p.estimate_row_count) AS estimate_row_count
    FROM sys.dm_exec_query_profiles AS p
    WHERE p.session_id = r.session_id
      AND p.request_id = r.request_id
    GROUP BY p.node_id
    ORDER BY p.node_id DESC
) AS leaf
OUTER APPLY
(
    -- The sort nearest the index insert; its row count is the rows already handed on to be written.
    SELECT TOP (1)
        p.node_id,
        SUM(p.row_count) AS row_count,
        SUM(p.estimate_row_count) AS estimate_row_count
    FROM sys.dm_exec_query_profiles AS p
    WHERE p.session_id = r.session_id
      AND p.request_id = r.request_id
      AND p.physical_operator_name = N'Sort'
    GROUP BY p.node_id
    ORDER BY p.node_id
) AS srt
OUTER APPLY
(
    SELECT TOP (1)
        p.node_id,
        MAX(p.physical_operator_name) AS physical_operator_name
    FROM sys.dm_exec_query_profiles AS p
    WHERE p.session_id = r.session_id
      AND p.request_id = r.request_id
    GROUP BY p.node_id
    HAVING MIN(p.close_time) = 0
    ORDER BY p.node_id DESC
) AS cur
OUTER APPLY
(
    SELECT COUNT(DISTINCT p.node_id) AS step_count
    FROM sys.dm_exec_query_profiles AS p
    WHERE p.session_id = r.session_id
      AND p.request_id = r.request_id
) AS steps
OUTER APPLY
(
    SELECT COUNT(DISTINCT p.node_id) AS step_number
    FROM sys.dm_exec_query_profiles AS p
    WHERE p.session_id = r.session_id
      AND p.request_id = r.request_id
      AND p.node_id >= cur.node_id
) AS pos
-- ALTER INDEX covers REBUILD; REORGANIZE runs as command DBCC; ALTER TABLE ... REBUILD rebuilds the whole table.
WHERE r.command IN ('CREATE INDEX', 'ALTER INDEX')
   OR (r.command = 'DBCC' AND stmt.statement_text LIKE '%ALTER%INDEX%REORGANIZE%')
   OR (r.command = 'ALTER TABLE'
       AND (stmt.statement_text LIKE '%ADD%INDEX%'
            OR stmt.statement_text LIKE '%PRIMARY%KEY%'
            OR stmt.statement_text LIKE '%UNIQUE%'
            OR stmt.statement_text LIKE '%REBUILD%'))
ORDER BY r.start_time;";

        private const string Identifier = @"(?:\[(?:[^\]]|\]\])+\]|""[^""]+""|[\w@#$]+)";
        private const string QualifiedName = Identifier + @"(?:\s*\.\s*" + Identifier + @")*";

        private static readonly Regex CreateIndexPattern = new Regex(
            @"\bCREATE\s+(?:UNIQUE\s+)?(?:(?:NON)?CLUSTERED\s+)?(?:COLUMNSTORE\s+|SPATIAL\s+|XML\s+|PRIMARY\s+XML\s+|SELECTIVE\s+XML\s+|JSON\s+|VECTOR\s+)?INDEX\s+(?<name>" + Identifier + @")",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AlterIndexPattern = new Regex(
            @"\bALTER\s+INDEX\s+(?<name>" + Identifier + @")\s+ON\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AlterTableIndexPattern = new Regex(
            @"\bALTER\s+TABLE\s+" + QualifiedName + @"\s+ADD\s+(?:CONSTRAINT\s+(?<name>" + Identifier + @")\s+(?<kind>PRIMARY\s+KEY|UNIQUE)|INDEX\s+(?<name>" + Identifier + @")|(?<kind>PRIMARY\s+KEY|UNIQUE))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ReorganizePattern = new Regex(
            @"\bALTER\s+INDEX\b[\s\S]*\bREORGANIZE\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CreateIndexTypePattern = new Regex(
            @"\bCREATE\s+(?<unique>UNIQUE\s+)?(?<clustering>(?:NON)?CLUSTERED\s+)?(?<kind>COLUMNSTORE\s+|SPATIAL\s+|PRIMARY\s+XML\s+|SELECTIVE\s+XML\s+|XML\s+|JSON\s+|VECTOR\s+)?INDEX\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex ResumePattern = new Regex(
            @"\bALTER\s+INDEX\b[\s\S]*\bRESUME\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex PartitionPattern = new Regex(
            @"\bPARTITION\s*=\s*(?<partition>\d+|ALL)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex OptionsPattern = new Regex(
            @"\b(?<name>SORT_IN_TEMPDB|MAXDOP|FILLFACTOR|PAD_INDEX|DATA_COMPRESSION|XML_COMPRESSION|DROP_EXISTING|IGNORE_DUP_KEY|STATISTICS_NORECOMPUTE|STATISTICS_INCREMENTAL|ALLOW_ROW_LOCKS|ALLOW_PAGE_LOCKS|OPTIMIZE_FOR_SEQUENTIAL_KEY|MAX_DURATION|LOB_COMPACTION|COMPRESS_ALL_ROW_GROUPS|COMPRESSION_DELAY)\s*=\s*(?<value>\w+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex SqlCommentPattern = new Regex(
            @"--[^\r\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);

        private static readonly Regex AlterAllIndexesPattern = new Regex(
            @"\bALTER\s+INDEX\s+ALL\s+ON\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex AlterTableRebuildPattern = new Regex(
            @"\bALTER\s+TABLE\s+" + QualifiedName + @"\s+REBUILD\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // The table follows "INDEX name ON" (CREATE INDEX, ALTER INDEX) or "ALTER TABLE".
        private static readonly Regex TableNamePattern = new Regex(
            @"\b(?:INDEX\s+" + Identifier + @"\s+ON|ALTER\s+TABLE)\s+(?<table>" + QualifiedName + @")",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex IdentifierPattern = new Regex(Identifier, RegexOptions.Compiled);

        // SSMS's own "Activity Monitor" command (Microsoft.SqlServer.Management.SqlStudio.ResourceMonitor).
        private static readonly Guid ActivityMonitorCommandSet = new Guid("49C9D70F-131E-4027-8394-32A5C84657D9");
        private const uint ActivityMonitorCommandId = 0x101;
        private const string ActivityMonitorWindowTypeName = "Microsoft.SqlServer.Management.SqlStudio.ResourceMonitor.ResourceMonitorToolWindow";
        private const string ActivityMonitorControlTypeName = "Microsoft.SqlServer.Management.SqlStudio.ResourceMonitor.ResourceMonitorControl";
        // Activity Monitor's sections come from its widgets in order: CpuMonitor -> Processes, WaitsMonitor -> Resource
        // Waits, IOMonitor -> Data File I/O, RequestMonitor -> Recent Expensive Queries, ActiveQueriesMonitor -> Active.
        private const string ProcessesWidgetTypeName = "Microsoft.SqlServer.Management.ResourceMonitoring.CpuMonitor";

        private readonly ObservableCollection<IndexOperation> _operations = new ObservableCollection<IndexOperation>();
        private readonly DispatcherTimer _refreshTimer = new DispatcherTimer();
        private List<ServerTarget> _servers = new List<ServerTarget>();
        private readonly DispatcherTimer _connectionWatchTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private string _serverKey = string.Empty;
        private bool _isRefreshing;
        private DataGridColumn _contextColumn;
        private bool _refreshingPlans;
        private readonly List<PlanTab> _planTabs = new List<PlanTab>();
        private string _activityMonitorNotice;
        private DateTime _activityMonitorNoticeUntil;

        public IndexMonitorWindowControl()
        {
            InitializeComponent();
            OperationsDataGrid.ItemsSource = _operations;
            SetUpColumnMenu();
            _refreshTimer.Tick += (sender, args) => { _ = RefreshAsync(); };
            _connectionWatchTimer.Tick += OnConnectionWatchTick;
        }

        private const string SettingsCollection = "IndexDDLMonitor";
        private const string HiddenColumnsProperty = "HiddenColumns";
        private const string FreezeColumnsProperty = "FreezeIdentityColumns";

        /// <summary>Server, Database, Table Name and Index Name: the columns that say which index a row is about.</summary>
        private const int IdentityColumnCount = 4;

        /// <summary>Each column's own name: some headers change at run time, such as "Current Step (2 of 5)".</summary>
        private readonly Dictionary<DataGridColumn, string> _columnNames = new Dictionary<DataGridColumn, string>();

        /// <summary>
        /// Right-clicking a column header opens a menu listing every column with a checkmark, like Object Explorer
        /// Details: clearing one hides that column. The hidden columns are remembered between SSMS sessions.
        /// </summary>
        private void SetUpColumnMenu()
        {
            foreach (var column in OperationsDataGrid.Columns)
            {
                _columnNames[column] = column.Header as string ?? string.Empty;
            }

            var menu = new ContextMenu();
            menu.Opened += OnColumnMenuOpened;
            var style = new Style(typeof(System.Windows.Controls.Primitives.DataGridColumnHeader), OperationsDataGrid.ColumnHeaderStyle);
            style.Setters.Add(new Setter(ContextMenuProperty, menu));
            OperationsDataGrid.ColumnHeaderStyle = style;

            try
            {
                var store = GetSettingsStore();
                if (store.PropertyExists(SettingsCollection, FreezeColumnsProperty) && store.GetBoolean(SettingsCollection, FreezeColumnsProperty))
                {
                    OperationsDataGrid.FrozenColumnCount = IdentityColumnCount;
                }

                if (store.PropertyExists(SettingsCollection, HiddenColumnsProperty))
                {
                    var hidden = new HashSet<string>(store.GetString(SettingsCollection, HiddenColumnsProperty)
                        .Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries));
                    foreach (var pair in _columnNames)
                    {
                        if (hidden.Contains(pair.Value))
                        {
                            pair.Key.Visibility = Visibility.Collapsed;
                        }
                    }
                }
            }
            catch
            {
                // Settings unavailable: every column is shown.
            }
        }

        private void OnColumnMenuOpened(object sender, RoutedEventArgs e)
        {
            var menu = (ContextMenu)sender;
            menu.Items.Clear();
            foreach (var column in OperationsDataGrid.Columns.OrderBy(column => column.DisplayIndex))
            {
                var item = new MenuItem
                {
                    Header = new TextBlock { Text = _columnNames[column] },
                    IsCheckable = true,
                    IsChecked = column.Visibility == Visibility.Visible,
                    StaysOpenOnClick = true,
                    Tag = column,
                };
                item.Click += OnColumnMenuItemClicked;
                menu.Items.Add(item);
            }

            menu.Items.Add(new Separator());
            var freeze = new MenuItem
            {
                Header = "Freeze First Columns",
                IsCheckable = true,
                IsChecked = OperationsDataGrid.FrozenColumnCount > 0,
                ToolTip = "Keep Server, Database, Table Name and Index Name in view while scrolling to the right",
            };
            freeze.Click += (s, args) =>
            {
                OperationsDataGrid.FrozenColumnCount = freeze.IsChecked ? IdentityColumnCount : 0;
                try
                {
                    var store = GetSettingsStore();
                    if (!store.CollectionExists(SettingsCollection))
                    {
                        store.CreateCollection(SettingsCollection);
                    }

                    store.SetBoolean(SettingsCollection, FreezeColumnsProperty, freeze.IsChecked);
                }
                catch
                {
                    // Not remembered, but still applied for this session.
                }
            };
            menu.Items.Add(freeze);

            var showAll = new MenuItem { Header = "Show All Columns" };
            showAll.Click += (s, args) =>
            {
                foreach (var column in OperationsDataGrid.Columns)
                {
                    column.Visibility = Visibility.Visible;
                }

                SaveHiddenColumns();
            };
            menu.Items.Add(showAll);
        }

        private void OnColumnMenuItemClicked(object sender, RoutedEventArgs e)
        {
            var item = (MenuItem)sender;
            var column = (DataGridColumn)item.Tag;
            if (!item.IsChecked && OperationsDataGrid.Columns.Count(other => other.Visibility == Visibility.Visible) <= 1)
            {
                // At least one column stays visible, or the header (and this menu) would disappear.
                item.IsChecked = true;
                return;
            }

            column.Visibility = item.IsChecked ? Visibility.Visible : Visibility.Collapsed;
            SaveHiddenColumns();
        }

        private void SaveHiddenColumns()
        {
            try
            {
                var hidden = string.Join("|", OperationsDataGrid.Columns
                    .Where(column => column.Visibility != Visibility.Visible)
                    .Select(column => _columnNames[column]));
                var store = GetSettingsStore();
                if (!store.CollectionExists(SettingsCollection))
                {
                    store.CreateCollection(SettingsCollection);
                }

                store.SetString(SettingsCollection, HiddenColumnsProperty, hidden);
            }
            catch
            {
                // Not remembered, but still applied for this session.
            }
        }

        private static Microsoft.VisualStudio.Settings.WritableSettingsStore GetSettingsStore()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return new Microsoft.VisualStudio.Shell.Settings.ShellSettingsManager(ServiceProvider.GlobalProvider)
                .GetWritableSettingsStore(Microsoft.VisualStudio.Settings.SettingsScope.UserSettings);
        }

        /// <summary>
        /// Refreshes as soon as a server is connected to (or disconnected from) Object Explorer, whatever the
        /// Auto-Refresh interval, including Manual.
        /// </summary>
        private void OnConnectionWatchTick(object sender, EventArgs e)
        {
            if (_isRefreshing)
            {
                return;
            }

            string key;
            try
            {
                key = GetServerKey(GetObjectExplorerServers());
            }
            catch
            {
                return;
            }

            if (!string.Equals(key, _serverKey, StringComparison.OrdinalIgnoreCase))
            {
                _ = RefreshAsync();
            }
        }

        private static string GetServerKey(IEnumerable<ServerTarget> servers)
        {
            return string.Join("|", servers.Select(server => server.DisplayName).OrderBy(name => name, StringComparer.OrdinalIgnoreCase));
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ApplyHeaderMinimumWidths();
            StartRefreshTimerIfEnabled();
            _connectionWatchTimer.Start();
            _ = RefreshAsync();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _refreshTimer.Stop();
            _connectionWatchTimer.Stop();
        }

        private void OnAboutClicked(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            new AboutDialog().ShowModal();
        }

        private void OnRefreshClicked(object sender, RoutedEventArgs e)
        {
            _ = RefreshAsync();
        }

        private void OnRefreshIntervalChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_refreshTimer == null)
            {
                return;
            }

            StartRefreshTimerIfEnabled();
        }

        private void StartRefreshTimerIfEnabled()
        {
            if (RefreshIntervalComboBox?.SelectedItem is ComboBoxItem selectedItem
                && int.TryParse(selectedItem.Tag as string, out var seconds)
                && seconds > 0)
            {
                _refreshTimer.Interval = TimeSpan.FromSeconds(seconds);
                _refreshTimer.Start();
            }
            else
            {
                _refreshTimer.Stop();
            }
        }

        private async Task RefreshAsync()
        {
            if (_isRefreshing)
            {
                return;
            }

            _isRefreshing = true;
            RefreshButton.IsEnabled = false;
            LastRefreshTextBlock.Text = "Refreshing...";
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                List<ServerTarget> servers;
                try
                {
                    servers = GetObjectExplorerServers();
                }
                catch (Exception exception)
                {
                    ShowError("Unable to read the Object Explorer connections: " + exception.Message);
                    return;
                }

                _servers = servers;
                _serverKey = GetServerKey(servers);
                if (servers.Count == 0)
                {
                    _operations.Clear();
                    UpdateStatus();
                    ShowWarning("Connect to a SQL Server instance in Object Explorer to start monitoring. Connected servers are picked up automatically.");
                    return;
                }

                var results = await Task.WhenAll(servers.Select(server => Task.Run(() => QueryServer(server))));

                var selected = OperationsDataGrid.SelectedItem as IndexOperation;
                _operations.Clear();
                foreach (var operation in results.SelectMany(result => result.Operations).OrderBy(operation => operation.StartTime))
                {
                    _operations.Add(operation);
                }

                if (selected != null)
                {
                    OperationsDataGrid.SelectedItem = _operations.FirstOrDefault(operation => operation.Server == selected.Server && operation.Spid == selected.Spid);
                }

                UpdateStatus(stopwatch.Elapsed);
                ApplyHeaderMinimumWidths();
                _ = RefreshPlanTabsAsync();

                var failures = results.Where(result => result.Error != null).ToList();
                if (failures.Count > 0)
                {
                    ShowError(string.Join(Environment.NewLine, failures.Select(failure => failure.Server + ": " + DescribeError(failure.Error))));
                }
                else if (_operations.Any(operation => !operation.HasProfileData && !operation.IsReorganize))
                {
                    ShowWarning("Index requests are visible, but SQL Server returned no lightweight profiling rows. Enable lightweight query profiling to see row counts and operator progress; the server's PercentComplete value is shown when available.");
                }
                else if (_activityMonitorNotice != null && DateTime.UtcNow < _activityMonitorNoticeUntil)
                {
                    ShowWarning(_activityMonitorNotice);
                }
                else
                {
                    ClearNotice();
                }
            }
            finally
            {
                if (LastRefreshTextBlock.Text == "Refreshing...")
                {
                    UpdateStatus(stopwatch.Elapsed);
                }

                _isRefreshing = false;
                RefreshButton.IsEnabled = true;
            }
        }

        private void UpdateStatus(TimeSpan? duration = null)
        {
            UpdateCurrentStepHeader();
            LastRefreshTextBlock.Text = "Last refresh: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
                + (duration.HasValue ? string.Format(System.Globalization.CultureInfo.CurrentCulture, " ({0:0.0} s)", duration.Value.TotalSeconds) : string.Empty);
            ActiveCountTextBlock.Text = "Active index operations: " + _operations.Count;
        }

        /// <summary>
        /// Reads the server connections at the top level of the Object Explorer tree.
        /// SSMS does not expose a public list of connected servers, so the tree is found by reflection;
        /// when that fails, the server of the selected Object Explorer node is used.
        /// </summary>
        private static List<ServerTarget> GetObjectExplorerServers()
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var objectExplorer = Package.GetGlobalService(typeof(IObjectExplorerService)) as IObjectExplorerService;
            if (objectExplorer == null)
            {
                throw new InvalidOperationException("The SSMS Object Explorer service is unavailable.");
            }

            var servers = new List<ServerTarget>();
            var tree = FindTreeView(objectExplorer);
            if (tree != null)
            {
                foreach (WinForms.TreeNode node in tree.Nodes)
                {
                    AddServer(servers, GetNodeConnection(node), tree, node);
                }
            }

            if (servers.Count == 0)
            {
                objectExplorer.GetSelectedNodes(out var count, out var selectedNodes);
                for (var index = 0; index < count && selectedNodes != null && index < selectedNodes.Length; index++)
                {
                    AddServer(servers, selectedNodes[index]?.Connection, null, null);
                }
            }

            return servers;
        }

        private static void AddServer(List<ServerTarget> servers, SqlOlapConnectionInfoBase connection, WinForms.TreeView tree, WinForms.TreeNode node)
        {
            if (!(connection is SqlConnectionInfo sqlConnection) || string.IsNullOrEmpty(sqlConnection.ServerName))
            {
                return;
            }

            var displayName = sqlConnection.ServerName;
            if (servers.Any(server => string.Equals(server.DisplayName, displayName, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            servers.Add(new ServerTarget { DisplayName = displayName, Connection = sqlConnection, Tree = tree, Node = node });
        }

        private static WinForms.TreeView FindTreeView(object objectExplorer)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (var type = objectExplorer.GetType(); type != null; type = type.BaseType)
            {
                foreach (var property in type.GetProperties(flags | BindingFlags.DeclaredOnly))
                {
                    if (typeof(WinForms.TreeView).IsAssignableFrom(property.PropertyType) && property.GetIndexParameters().Length == 0)
                    {
                        if (property.GetValue(objectExplorer) is WinForms.TreeView tree)
                        {
                            return tree;
                        }
                    }
                }

                foreach (var field in type.GetFields(flags | BindingFlags.DeclaredOnly))
                {
                    if (typeof(WinForms.TreeView).IsAssignableFrom(field.FieldType) && field.GetValue(objectExplorer) is WinForms.TreeView tree)
                    {
                        return tree;
                    }
                }
            }

            return null;
        }

        private static SqlOlapConnectionInfoBase GetNodeConnection(WinForms.TreeNode node)
        {
            if (node is INodeInformation information)
            {
                return information.Connection;
            }

            var containedItem = node.GetType().GetProperty("ContainedItem", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(node);
            if (containedItem is INavigableItem navigableItem)
            {
                return navigableItem.Context?.Connection;
            }

            if (node is IServiceProvider serviceProvider && serviceProvider.GetService(typeof(INodeInformation)) is INodeInformation serviceInformation)
            {
                return serviceInformation.Connection;
            }

            return null;
        }

        private static ServerResult QueryServer(ServerTarget server)
        {
            var result = new ServerResult { Server = server.DisplayName };
            ServerConnection connection = null;
            try
            {
                var connectionInfo = (SqlConnectionInfo)server.Connection.Copy();
                connectionInfo.ApplicationName = ApplicationName;
                connectionInfo.QueryTimeout = 30;

                connection = new ServerConnection(connectionInfo);
                var data = connection.ExecuteWithResults(MonitoringQuery);
                if (data.Tables.Count > 0)
                {
                    foreach (DataRow row in data.Tables[0].Rows)
                    {
                        result.Operations.Add(ReadOperation(server.DisplayName, row));
                    }

                    ResolveTableSchemas(connection, result.Operations);
                    ResolveIndexMetadata(connection, server.DisplayName, result.Operations);
                }
            }
            catch (Exception exception)
            {
                result.Error = exception;
            }
            finally
            {
                try
                {
                    connection?.Disconnect();
                }
                catch
                {
                    // Closing a monitoring connection must not hide the query result.
                }
            }

            return result;
        }

        private static IndexOperation ReadOperation(string server, DataRow row)
        {
            var hasProfileData = !row.IsNull("LeafNode");
            var percent = row.IsNull("PercentComplete") ? 0.0 : Convert.ToDouble(row["PercentComplete"]);
            var startTime = Convert.ToDateTime(row["StartTime"]);
            var elapsed = TimeSpan.FromMilliseconds(Convert.ToInt64(row["ElapsedTime"]));

            // SQL Server fills estimated_completion_time only for some commands (not CREATE INDEX).
            // Otherwise extrapolate from the progress so far: remaining = elapsed * (100 - p) / p.
            var serverRemaining = row.IsNull("EstimatedRemainingTime") ? 0L : Convert.ToInt64(row["EstimatedRemainingTime"]);
            TimeSpan? remaining = null;
            if (serverRemaining > 0)
            {
                remaining = TimeSpan.FromMilliseconds(serverRemaining);
            }
            else if (percent > 0.0 && percent < 100.0)
            {
                remaining = TimeSpan.FromMilliseconds(elapsed.TotalMilliseconds * (100.0 - percent) / percent);
            }

            // Server clock, like the Started column: start + elapsed is the server's current time.
            var estimatedEnd = remaining.HasValue ? startTime + elapsed + remaining.Value : (DateTime?)null;

            var statement = row.IsNull("RunningStatement") ? string.Empty : ((string)row["RunningStatement"]).Trim();
            var blockedBy = row.IsNull("BlockedBy") ? 0 : Convert.ToInt32(row["BlockedBy"]);
            var blockedSessions = row.IsNull("BlockedSessions") ? string.Empty : (string)row["BlockedSessions"];

            var operation = new IndexOperation
            {
                Server = server,
                Spid = Convert.ToInt32(row["SPID"]),
                DatabaseName = row.IsNull("DatabaseName") ? string.Empty : (string)row["DatabaseName"],
                LoginName = row.IsNull("LoginName") ? string.Empty : (string)row["LoginName"],
                HostName = row.IsNull("HostName") ? string.Empty : (string)row["HostName"],
                ProgramName = row.IsNull("ProgramName") ? string.Empty : (string)row["ProgramName"],
                TableName = GetTableName(statement, string.Empty),
                TableNeedsSchema = !StatementNamesSchema(statement),
                IndexName = GetIndexName(statement),
                // REORGANIZE has no query plan, so it has no operator steps; its progress comes from percent_complete.
                CurrentStep = IsReorganize(statement) ? "Reorganizing" : FormatCurrentStep(row, hasProfileData),
                IsReorganize = IsReorganize(statement),
                StepNumber = row.IsNull("StepNumber") ? (int?)null : Convert.ToInt32(row["StepNumber"]),
                StepCount = row.IsNull("StepCount") ? (int?)null : Convert.ToInt32(row["StepCount"]),
                RowsProcessed = row.IsNull("RowsProcessed") ? (long?)null : Convert.ToInt64(row["RowsProcessed"]),
                EstimatedTotalRows = row.IsNull("EstimatedTotalRows") ? (long?)null : Convert.ToInt64(row["EstimatedTotalRows"]),
                PercentComplete = Math.Max(0.0, Math.Min(100.0, percent)),
                StartTime = startTime,
                ElapsedTime = FormatDuration(elapsed),
                EstimatedRemainingTime = remaining.HasValue ? FormatDuration(remaining.Value) : string.Empty,
                EstimatedEndTime = estimatedEnd,
                Blocking = blockedSessions.Length > 0 ? "Yes" : "No",
                BlockingDetails = blockedSessions.Length > 0 ? "Blocking sessions: " + blockedSessions : "Not blocking other sessions",
                Blocked = blockedBy != 0 ? "Yes" : "No",
                BlockedDetails = DescribeBlockedBy(blockedBy, row.IsNull("WaitType") ? null : (string)row["WaitType"], row.IsNull("WaitTimeMs") ? 0 : Convert.ToInt64(row["WaitTimeMs"])),
                Dop = row.IsNull("Dop") ? (int?)null : Convert.ToInt32(row["Dop"]),
                RunningStatement = Regex.Replace(statement, @"\s+", " "),
                RunningStatementFull = statement,
                HasProfileData = hasProfileData,
                Operation = GetOperationKind(statement),
                IndexType = GetIndexTypeFromStatement(statement),
                Partition = GetPartition(statement),
                Options = GetOptions(statement),
                LogBytesUsed = row.IsNull("LogBytesUsed") ? (long?)null : Convert.ToInt64(row["LogBytesUsed"]),
                LogUsed = row.IsNull("LogBytesUsed") ? string.Empty : FormatBytes(Convert.ToInt64(row["LogBytesUsed"])),
            };

            SetUnique(operation, operation.IndexType);
            ApplyOnlineAndResumable(operation, null, null);
            return operation;
        }

        private static string FormatCurrentStep(DataRow row, bool hasProfileData)
        {
            if (!hasProfileData)
            {
                return "Profiling unavailable";
            }

            var name = row.IsNull("CurrentStep") ? "Unknown operator" : ((string)row["CurrentStep"]).Trim();
            return row.IsNull("StepNumber") ? name + " (finishing)" : name;
        }

        /// <summary>The header carries "(x of y)" for the selected row, or the first row when none is selected.</summary>
        private void UpdateCurrentStepHeader()
        {
            var operation = OperationsDataGrid.SelectedItem as IndexOperation ?? _operations.FirstOrDefault();
            CurrentStepColumn.Header = operation?.StepNumber != null && operation.StepCount != null
                ? string.Format("Current Step ({0} of {1})", operation.StepNumber, operation.StepCount)
                : "Current Step";
            ApplyHeaderMinimumWidth(CurrentStepColumn);
        }

        /// <summary>
        /// Sizes every column: wide enough by default to show its header and its values in full, and resizable by
        /// dragging down to its header text. A column the user has resized keeps that width.
        /// </summary>
        private void ApplyHeaderMinimumWidths()
        {
            foreach (var column in OperationsDataGrid.Columns)
            {
                ApplyHeaderMinimumWidth(column);
            }
        }

        private double MeasureText(string text, FontWeight? weight = null)
        {
            var formatted = new FormattedText(
                text ?? string.Empty,
                System.Globalization.CultureInfo.CurrentUICulture,
                FlowDirection,
                new Typeface(FontFamily, FontStyle, weight ?? FontWeight, FontStretch),
                FontSize,
                Brushes.Black,
                VisualTreeHelper.GetDpi(this).PixelsPerDip);
            return Math.Ceiling(formatted.WidthIncludingTrailingWhitespace);
        }

        /// <summary>The width the monitor last gave each column; a different width means the user resized it.</summary>
        private readonly Dictionary<DataGridColumn, double> _autoWidths = new Dictionary<DataGridColumn, double>();

        /// <summary>Columns the user has resized: no longer sized automatically.</summary>
        private readonly HashSet<DataGridColumn> _userSizedColumns = new HashSet<DataGridColumn>();

        private void ApplyHeaderMinimumWidth(DataGridColumn column)
        {
            if (!(column.Header is string header) || header.Length == 0)
            {
                return;
            }

            // A column can be dragged as narrow as its header text (plus the header padding), not narrower.
            var headerWidth = MeasureText(header);
            column.MinWidth = headerWidth + 12;

            if (_userSizedColumns.Contains(column))
            {
                return;
            }

            if (_autoWidths.TryGetValue(column, out var given) && column.Width.IsAbsolute && Math.Abs(column.Width.Value - given) > 0.5)
            {
                // Dragged to another width since the monitor last sized it: keep the user's width from now on.
                _userSizedColumns.Add(column);
                return;
            }

            var width = GetDefaultWidth(column, headerWidth);

            // Only grows, so widths don't jump around between refreshes.
            if (given > width)
            {
                width = given;
            }

            if (!column.Width.IsAbsolute || Math.Abs(column.Width.Value - width) > 0.5)
            {
                column.Width = new DataGridLength(width);
            }

            _autoWidths[column] = width;
        }

        /// <summary>The header (with room for the sort arrow) and the longest value, so nothing is cropped.</summary>
        private double GetDefaultWidth(DataGridColumn column, double headerWidth)
        {
            var width = headerWidth + 20;

            if (column == RunningStatementColumn)
            {
                // About 100 characters of statement text; the tooltip and Copy Cell give the full statement.
                var sample = string.Concat(Enumerable.Repeat("CREATE NONCLUSTERED INDEX [IX_Name] ON [dbo].[Table] ([Column]) WITH (ONLINE = ON) ", 2)).Substring(0, 100);
                return Math.Max(width, MeasureText(sample) + 16);
            }

            if (column == ProgressColumn || column == PlanColumn)
            {
                // The bar and the "..." button fit any width: just the header.
                return width;
            }

            if (column == ApplicationColumn)
            {
                // About 30 characters of the application name; the tooltip shows the full name.
                return Math.Max(width, MeasureText("Microsoft SQL Server Managemen") + 14);
            }

            if (column == StartedColumn || column == EstimatedEndColumn)
            {
                // Always room for a full date and time, even before the first operation appears.
                width = Math.Max(width, MeasureText("2026-12-31 23:59:59", FontWeights.SemiBold) + 14);
            }

            foreach (var operation in _operations)
            {
                // Measured semi-bold, as the red Yes cells are drawn, plus the cell padding.
                width = Math.Max(width, MeasureText(GetCopyText(operation, column), FontWeights.SemiBold) + 14);
            }

            return Math.Ceiling(width);
        }

        private void OnGridSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateCurrentStepHeader();
        }

        private static string DescribeBlockedBy(int blockedBy, string waitType, long waitTimeMs)
        {
            string blocker;
            switch (blockedBy)
            {
                case 0:
                    return "Not blocked";
                case -2:
                    blocker = "an orphaned distributed transaction";
                    break;
                case -3:
                    blocker = "a deferred recovery transaction";
                    break;
                case -4:
                    blocker = "a latch owner that cannot be determined";
                    break;
                default:
                    blocker = blockedBy > 0 ? "session " + blockedBy : "session id " + blockedBy;
                    break;
            }

            var details = "Blocked by " + blocker;
            if (!string.IsNullOrEmpty(waitType))
            {
                details += Environment.NewLine + "Wait: " + waitType + " for " + FormatDuration(TimeSpan.FromMilliseconds(waitTimeMs));
            }

            return details;
        }

        private static string StripComments(string statement)
        {
            return string.IsNullOrEmpty(statement) ? string.Empty : SqlCommentPattern.Replace(statement, " ");
        }

        /// <summary>
        /// Sets Online and Resumable from the statement and, when the statement does not say, from the database's
        /// ELEVATE_ONLINE / ELEVATE_RESUMABLE settings (SQL Server 2019 and later; null when unknown).
        /// </summary>
        private static void ApplyOnlineAndResumable(IndexOperation operation, string elevateOnline, string elevateResumable)
        {
            var text = StripComments(operation.RunningStatementFull);

            if (IsReorganize(text))
            {
                operation.Online = "Yes";
                operation.OnlineDetails = "REORGANIZE always runs online: the table stays available.";
                operation.Resumable = "No";
                operation.ResumableDetails = "REORGANIZE isn't resumable, but stopping it keeps the work done so far.";
                return;
            }

            var resumeCommand = ResumePattern.IsMatch(text);
            var resumableOption = OptionValue(text, "RESUMABLE");
            var resumable = resumeCommand || string.Equals(resumableOption, "ON", StringComparison.OrdinalIgnoreCase);
            var resumableElevated = !resumable && resumableOption == null && IsElevated(elevateResumable);

            if (resumeCommand)
            {
                operation.Resumable = "Yes";
                operation.ResumableDetails = "Resuming a paused resumable operation: it can be paused again (ALTER INDEX ... PAUSE) without losing progress.";
            }
            else if (resumable)
            {
                operation.Resumable = "Yes";
                operation.ResumableDetails = "Runs with RESUMABLE = ON: it can be paused (ALTER INDEX ... PAUSE) or survive a failure without losing progress.";
            }
            else if (resumableElevated)
            {
                operation.Resumable = "Yes";
                operation.ResumableDetails = "Resumable through the database setting ELEVATE_RESUMABLE = " + elevateResumable + " (if this operation supports it).";
            }
            else
            {
                operation.Resumable = "No";
                operation.ResumableDetails = "Not resumable: stopping it rolls back all the work done so far.";
            }

            var onlineOption = OptionValue(text, "ONLINE");
            if (string.Equals(onlineOption, "ON", StringComparison.OrdinalIgnoreCase) || resumeCommand || resumable)
            {
                operation.Online = "Yes";
                operation.OnlineDetails = "Runs online: the table stays available for reads and writes, apart from short locks at the start and end.";
            }
            else if (onlineOption == null && (resumableElevated || IsElevated(elevateOnline)))
            {
                operation.Online = "Yes";
                operation.OnlineDetails = "Online through the database setting " + (resumableElevated ? "ELEVATE_RESUMABLE = " + elevateResumable : "ELEVATE_ONLINE = " + elevateOnline) + " (if this operation supports it).";
            }
            else
            {
                operation.Online = "No";
                operation.OnlineDetails = "Runs offline: the table, or the index being built, is locked until the operation finishes.";
            }
        }

        private static bool IsElevated(string setting)
        {
            return !string.IsNullOrEmpty(setting) && !string.Equals(setting, "OFF", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>The value of a WITH option such as ONLINE = ON (null when the statement doesn't set it).</summary>
        private static string OptionValue(string text, string option)
        {
            var match = Regex.Match(text, @"\b" + option + @"\s*=\s*(?<value>\w+)", RegexOptions.IgnoreCase);
            return match.Success ? match.Groups["value"].Value.ToUpperInvariant() : null;
        }

        private static string GetOperationKind(string statement)
        {
            var text = StripComments(statement);
            if (text.Length == 0)
            {
                return string.Empty;
            }

            if (IsReorganize(text))
            {
                return "Reorganize";
            }

            if (ResumePattern.IsMatch(text))
            {
                return "Resume";
            }

            if (AlterTableRebuildPattern.IsMatch(text))
            {
                return "Rebuild Table";
            }

            if (Regex.IsMatch(text, @"\bALTER\s+INDEX\b[\s\S]*\bREBUILD\b", RegexOptions.IgnoreCase))
            {
                return "Rebuild";
            }

            if (CreateIndexPattern.IsMatch(text))
            {
                return string.Equals(OptionValue(text, "DROP_EXISTING"), "ON", StringComparison.Ordinal) ? "Recreate" : "Create";
            }

            var match = AlterTableIndexPattern.Match(text);
            if (match.Success)
            {
                var kind = match.Groups["kind"].Value.ToUpperInvariant();
                if (kind.StartsWith("PRIMARY", StringComparison.Ordinal))
                {
                    return "Add Primary Key";
                }

                return kind == "UNIQUE" ? "Add Unique Constraint" : "Add Index";
            }

            return string.Empty;
        }

        /// <summary>
        /// The index type the statement states (CREATE INDEX, ALTER TABLE ... ADD). ALTER INDEX names an existing
        /// index, whose type is read from the database later; empty until then.
        /// </summary>
        private static string GetIndexTypeFromStatement(string statement)
        {
            var text = StripComments(statement);
            if (text.Length == 0)
            {
                return string.Empty;
            }

            if (AlterAllIndexesPattern.IsMatch(text))
            {
                return "All";
            }

            var create = CreateIndexTypePattern.Match(text);
            if (create.Success)
            {
                var kind = Regex.Replace(create.Groups["kind"].Value, @"\s+", " ").Trim().ToUpperInvariant();
                var clustering = create.Groups["clustering"].Value.Trim().ToUpperInvariant();
                string type;
                switch (kind)
                {
                    case "COLUMNSTORE":
                        type = (clustering == "CLUSTERED" ? "Clustered" : "Nonclustered") + " Columnstore";
                        break;
                    case "":
                        type = clustering == "CLUSTERED" ? "Clustered" : "Nonclustered";
                        break;
                    default:
                        type = ToTitleCase(kind);
                        break;
                }

                return (create.Groups["unique"].Success ? "Unique " : string.Empty) + type;
            }

            var constraint = AlterTableIndexPattern.Match(text);
            if (constraint.Success)
            {
                var kind = constraint.Groups["kind"].Value.ToUpperInvariant();
                var tail = text.Substring(constraint.Index + constraint.Length);
                var clustering = Regex.Match(tail, @"^\s*(?<c>NONCLUSTERED|CLUSTERED)\b", RegexOptions.IgnoreCase);
                if (kind.StartsWith("PRIMARY", StringComparison.Ordinal))
                {
                    // A primary key is clustered unless it says NONCLUSTERED (or the table already has a clustered index).
                    return "Unique " + (clustering.Success ? ToTitleCase(clustering.Groups["c"].Value) : "Clustered");
                }

                if (kind == "UNIQUE")
                {
                    return "Unique " + (clustering.Success ? ToTitleCase(clustering.Groups["c"].Value) : "Nonclustered");
                }

                return clustering.Success ? ToTitleCase(clustering.Groups["c"].Value) : "Nonclustered";
            }

            return string.Empty;
        }

        private static string GetPartition(string statement)
        {
            var match = PartitionPattern.Match(StripComments(statement));
            if (!match.Success)
            {
                return string.Empty;
            }

            var value = match.Groups["partition"].Value;
            return string.Equals(value, "ALL", StringComparison.OrdinalIgnoreCase) ? "All" : value;
        }

        /// <summary>The WITH options, apart from ONLINE and RESUMABLE, which have their own columns.</summary>
        private static string GetOptions(string statement)
        {
            var text = StripComments(statement);
            var options = OptionsPattern.Matches(text).Cast<Match>()
                .Select(match => match.Groups["name"].Value.ToUpperInvariant() + "=" + match.Groups["value"].Value.ToUpperInvariant())
                .ToList();
            if (Regex.IsMatch(text, @"\bWAIT_AT_LOW_PRIORITY\b", RegexOptions.IgnoreCase))
            {
                options.Add("WAIT_AT_LOW_PRIORITY");
            }

            return string.Join(", ", options.Distinct());
        }

        private static string ToTitleCase(string upper)
        {
            return string.Join(" ", upper.Split(new[] { ' ', '_' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(word => word == "XML" || word == "JSON" ? word : word.Substring(0, 1).ToUpperInvariant() + word.Substring(1).ToLowerInvariant()));
        }

        private static string FormatBytes(long bytes)
        {
            var culture = System.Globalization.CultureInfo.CurrentCulture;
            if (bytes >= 1L << 30)
            {
                return (bytes / (double)(1L << 30)).ToString("N2", culture) + " GB";
            }

            if (bytes >= 1L << 20)
            {
                return (bytes / (double)(1L << 20)).ToString("N1", culture) + " MB";
            }

            return (bytes / 1024.0).ToString("N0", culture) + " KB";
        }

        private static bool IsReorganize(string statement)
        {
            return !string.IsNullOrEmpty(statement) && ReorganizePattern.IsMatch(statement);
        }

        private static string GetIndexName(string statement)
        {
            if (string.IsNullOrEmpty(statement))
            {
                return string.Empty;
            }

            if (AlterAllIndexesPattern.IsMatch(statement))
            {
                return "(all indexes)";
            }

            if (AlterTableRebuildPattern.IsMatch(statement))
            {
                return "(table rebuild)";
            }

            var match = CreateIndexPattern.Match(statement);
            if (!match.Success)
            {
                match = AlterIndexPattern.Match(statement);
            }

            if (match.Success)
            {
                return Unquote(match.Groups["name"].Value);
            }

            match = AlterTableIndexPattern.Match(statement);
            if (match.Success)
            {
                if (match.Groups["name"].Success)
                {
                    return Unquote(match.Groups["name"].Value);
                }

                return "(system-named " + Regex.Replace(match.Groups["kind"].Value.ToUpperInvariant(), @"\s+", " ") + ")";
            }

            return string.Empty;
        }

        /// <summary>
        /// The table as schema.table. When the statement names no schema, the schema comes from the session's
        /// object locks, which hold the table being indexed.
        /// </summary>
        private static bool StatementNamesSchema(string statement)
        {
            var match = string.IsNullOrEmpty(statement) ? Match.Empty : TableNamePattern.Match(statement);
            return match.Success && IdentifierPattern.Matches(match.Groups["table"].Value).Count >= 2;
        }

        /// <summary>
        /// For statements that name no schema, reads the schema from the session's object locks (the table being
        /// indexed is always locked). sys.dm_tran_locks can be slow on a busy server, so it is only queried then.
        /// </summary>
        private static void ResolveTableSchemas(ServerConnection connection, List<IndexOperation> operations)
        {
            var pending = operations.Where(operation => operation.TableNeedsSchema).ToList();
            if (pending.Count == 0)
            {
                return;
            }

            // Names come from the database's catalog views read uncommitted, not OBJECT_NAME()/OBJECT_SCHEMA_NAME():
            // those wait for the schema-modification lock that ALTER TABLE ... ADD PRIMARY KEY and offline rebuilds
            // hold for the whole operation, which would block the monitor (and show it as a blocked session).
            foreach (var group in pending.Where(operation => !string.IsNullOrEmpty(operation.DatabaseName)).GroupBy(operation => operation.DatabaseName))
            {
                try
                {
                    var database = QuoteName(group.Key);
                    var spids = string.Join(", ", group.Select(operation => operation.Spid.ToString(System.Globalization.CultureInfo.InvariantCulture)).Distinct());
                    var data = connection.ExecuteWithResults(@"SET LOCK_TIMEOUT 1000; SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;
SELECT DISTINCT l.request_session_id AS Spid, s.name + N'.' + o.name AS ObjectName
FROM sys.dm_tran_locks AS l
JOIN " + database + @".sys.objects AS o ON o.object_id = l.resource_associated_entity_id
JOIN " + database + @".sys.schemas AS s ON s.schema_id = o.schema_id
WHERE l.resource_type = 'OBJECT'
    AND l.resource_database_id = DB_ID(N'" + group.Key.Replace("'", "''") + @"')
    AND l.request_session_id IN (" + spids + ");");
                    if (data.Tables.Count == 0)
                    {
                        continue;
                    }

                    foreach (var operation in group)
                    {
                        var locked = string.Join("|", data.Tables[0].Rows.Cast<DataRow>()
                            .Where(row => Convert.ToInt32(row["Spid"]) == operation.Spid && !row.IsNull("ObjectName"))
                            .Select(row => (string)row["ObjectName"]));
                        operation.TableName = GetTableName(operation.RunningStatementFull, locked);
                    }
                }
                catch
                {
                    // The table name without its schema is still shown.
                }
            }
        }

        private sealed class IndexMetadata
        {
            public string IndexType { get; set; }
            public string ElevateOnline { get; set; }

            /// <summary>Whether the index is unique, from sys.indexes; null when only the plan could be read.</summary>
            public bool? IsUnique { get; set; }
            public string ElevateResumable { get; set; }

            /// <summary>True when a lookup failed, usually because the operation briefly locks the index's metadata as it starts.</summary>
            public bool Retry { get; set; }
        }

        /// <summary>Metadata per running operation (server, SPID, start time): read once, not on every refresh.</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IndexMetadata> MetadataCache =
            new System.Collections.Concurrent.ConcurrentDictionary<string, IndexMetadata>();

        /// <summary>
        /// Reads, from each operation's database, the type of an existing index (ALTER INDEX, ALTER TABLE REBUILD)
        /// and the ELEVATE_ONLINE / ELEVATE_RESUMABLE settings. The table may be locked by the operation, so the
        /// lookups don't wait for locks: anything that can't be read is left as the statement describes it.
        /// </summary>
        private static void ResolveIndexMetadata(ServerConnection connection, string server, List<IndexOperation> operations)
        {
            var current = new HashSet<string>();
            foreach (var operation in operations)
            {
                var key = server + "|" + operation.Spid.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + operation.StartTime.Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture);
                current.Add(key);
                var metadata = MetadataCache.GetOrAdd(key, _ => ReadIndexMetadata(connection, operation));
                if (metadata.Retry)
                {
                    // Don't keep a failed lookup for the whole operation: try again on the next refresh.
                    MetadataCache.TryRemove(key, out _);
                }

                if (operation.IndexType.Length == 0 && !string.IsNullOrEmpty(metadata.IndexType))
                {
                    operation.IndexType = metadata.IndexType;
                    if (metadata.IsUnique.HasValue)
                    {
                        operation.Unique = metadata.IsUnique.Value ? "Yes" : "No";
                        operation.UniqueDetails = null;
                    }
                    else
                    {
                        operation.Unique = "Unknown";
                        operation.UniqueDetails = "Couldn't be read from the database's catalog, so the index type comes from the operation's plan, which doesn't say whether the index is unique.";
                    }
                }

                ApplyOnlineAndResumable(operation, metadata.ElevateOnline, metadata.ElevateResumable);
            }

            foreach (var stale in MetadataCache.Keys.Where(key => key.StartsWith(server + "|", StringComparison.Ordinal) && !current.Contains(key)).ToList())
            {
                MetadataCache.TryRemove(stale, out _);
            }
        }

        private static IndexMetadata ReadIndexMetadata(ServerConnection connection, IndexOperation operation)
        {
            var metadata = new IndexMetadata();
            if (string.IsNullOrEmpty(operation.DatabaseName))
            {
                return metadata;
            }

            var database = QuoteName(operation.DatabaseName);
            const string NoWaiting = "SET LOCK_TIMEOUT 1000; SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;\n";

            var tableRebuild = operation.IndexName == "(table rebuild)";
            if (operation.IndexType.Length == 0 && operation.TableName.Length > 0 && (tableRebuild || !operation.IndexName.StartsWith("(", StringComparison.Ordinal)))
            {
                try
                {
                    // Find the table by name through sys.objects rather than OBJECT_ID(): during an offline rebuild of a
                    // clustered index OBJECT_ID() waits for the operation's schema lock, but these catalog views,
                    // read uncommitted, still answer.
                    var parts = operation.TableName.Split('.');
                    var tableName = parts[parts.Length - 1].Replace("'", "''");
                    var schemaFilter = parts.Length > 1 ? "s.name = N'" + parts[parts.Length - 2].Replace("'", "''") + "' AND " : string.Empty;
                    var filter = tableRebuild
                        ? "i.index_id IN (0, 1)"
                        : "i.name = N'" + operation.IndexName.Replace("'", "''") + "'";
                    var data = connection.ExecuteWithResults(NoWaiting + @"
SELECT TOP (1) i.type_desc AS TypeDesc, i.is_unique AS IsUnique
FROM " + database + @".sys.indexes AS i
JOIN " + database + @".sys.objects AS o ON o.object_id = i.object_id
JOIN " + database + @".sys.schemas AS s ON s.schema_id = o.schema_id
WHERE " + schemaFilter + "o.name = N'" + tableName + @"' AND o.type IN ('U', 'V')
  AND " + filter + @"
ORDER BY CASE WHEN s.name = N'dbo' THEN 0 ELSE 1 END, i.index_id;");
                    if (data.Tables.Count > 0 && data.Tables[0].Rows.Count > 0)
                    {
                        var row = data.Tables[0].Rows[0];
                        var type = ToTitleCase(((string)row["TypeDesc"]).Replace("_", " "));
                        metadata.IndexType = type;
                        metadata.IsUnique = Convert.ToBoolean(row["IsUnique"]);
                    }
                }
                catch
                {
                    // Couldn't read the catalog (locked or not visible). The operation's own plan names the index and
                    // its kind without taking locks; if that fails too, look again on the next refresh.
                    metadata.IndexType = ReadIndexKindFromPlan(connection, operation, tableRebuild);
                    metadata.Retry = string.IsNullOrEmpty(metadata.IndexType);
                }
            }

            try
            {
                // sys.database_scoped_configurations has these settings on SQL Server 2019 and later.
                var data = connection.ExecuteWithResults(NoWaiting + @"
SELECT CONVERT(nvarchar(60), c.name) AS Name, CONVERT(nvarchar(60), c.value) AS Value
FROM " + database + @".sys.database_scoped_configurations AS c
WHERE c.name IN (N'ELEVATE_ONLINE', N'ELEVATE_RESUMABLE');");
                if (data.Tables.Count > 0)
                {
                    foreach (DataRow row in data.Tables[0].Rows)
                    {
                        var value = row.IsNull("Value") ? null : ((string)row["Value"]).Trim();
                        if ((string)row["Name"] == "ELEVATE_ONLINE")
                        {
                            metadata.ElevateOnline = value;
                        }
                        else
                        {
                            metadata.ElevateResumable = value;
                        }
                    }
                }
            }
            catch
            {
                // Older SQL Server: no elevation settings.
            }

            return metadata;
        }

        /// <summary>
        /// Reads the index kind (Clustered, Nonclustered, Heap, Columnstore...) from the running operation's plan,
        /// which SQL Server serves without locks. The plan doesn't say whether the index is unique.
        /// </summary>
        private static string ReadIndexKindFromPlan(ServerConnection connection, IndexOperation operation, bool tableRebuild)
        {
            try
            {
                // The live plan (SQL Server 2016 SP1 and later) is there even when the plan isn't cached.
                var spid = operation.Spid.ToString(System.Globalization.CultureInfo.InvariantCulture);
                var planXml = ReadPlanXml(connection, "SELECT CONVERT(nvarchar(max), x.query_plan) AS PlanXml FROM sys.dm_exec_query_statistics_xml(" + spid + ") AS x;")
                    ?? ReadPlanXml(connection, "SELECT CONVERT(nvarchar(max), p.query_plan) AS PlanXml FROM sys.dm_exec_requests AS r CROSS APPLY sys.dm_exec_query_plan(r.plan_handle) AS p WHERE r.session_id = " + spid + ";");
                if (planXml == null)
                {
                    return string.Empty;
                }

                var plan = System.Xml.Linq.XDocument.Parse(planXml);
                var index = QuoteName(operation.IndexName);
                var table = QuoteName(operation.TableName.Split('.').Last());
                var target = plan.Descendants()
                    .Where(element => element.Name.LocalName == "Object")
                    .Select(element => new
                    {
                        Table = (string)element.Attribute("Table"),
                        Index = (string)element.Attribute("Index"),
                        Kind = (string)element.Attribute("IndexKind"),
                        Storage = (string)element.Attribute("Storage"),
                    })
                    .FirstOrDefault(element => !string.IsNullOrEmpty(element.Kind) && (tableRebuild
                        ? string.Equals(element.Table, table, StringComparison.OrdinalIgnoreCase) && (element.Kind == "Clustered" || element.Kind == "Heap")
                        : string.Equals(element.Index, index, StringComparison.OrdinalIgnoreCase)));
                if (target == null)
                {
                    return string.Empty;
                }

                string kind;
                switch (target.Kind)
                {
                    case "NonClustered": kind = "Nonclustered"; break;
                    case "NonClusteredHash": kind = "Nonclustered Hash"; break;
                    case "ViewClustered": kind = "Clustered"; break;
                    case "ViewNonClustered": kind = "Nonclustered"; break;
                    case "PrimaryXML":
                    case "SecondaryXML":
                    case "SelectiveXML":
                    case "SecondarySelectiveXML": kind = "XML"; break;
                    default: kind = target.Kind; break;
                }

                return string.Equals(target.Storage, "ColumnStore", StringComparison.OrdinalIgnoreCase) ? kind + " Columnstore" : kind;
            }
            catch
            {
                return string.Empty;
            }
        }

        /// <summary>Moves "Unique" from the index type the statement describes into the Unique column.</summary>
        private static void SetUnique(IndexOperation operation, string statementType)
        {
            if (string.IsNullOrEmpty(statementType) || statementType == "All")
            {
                // Not described by the statement (looked up later), or several indexes at once.
                operation.Unique = string.Empty;
                return;
            }

            var unique = statementType.StartsWith("Unique ", StringComparison.Ordinal);
            operation.Unique = unique ? "Yes" : "No";
            operation.IndexType = unique ? statementType.Substring("Unique ".Length) : statementType;
        }

        private static string ReadPlanXml(ServerConnection connection, string query)
        {
            try
            {
                var data = connection.ExecuteWithResults(query);
                return data.Tables.Count > 0 && data.Tables[0].Rows.Count > 0 && !data.Tables[0].Rows[0].IsNull("PlanXml")
                    ? (string)data.Tables[0].Rows[0]["PlanXml"]
                    : null;
            }
            catch
            {
                return null;
            }
        }

        private static string QuoteName(string name)
        {
            return "[" + name.Replace("]", "]]") + "]";
        }

        private static string GetTableName(string statement, string lockedObjects)
        {
            var locked = lockedObjects.Split(new[] { '|' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(name => !name.StartsWith("sys.", StringComparison.OrdinalIgnoreCase))
                .ToList();

            var match = string.IsNullOrEmpty(statement) ? Match.Empty : TableNamePattern.Match(statement);
            if (!match.Success)
            {
                return locked.Count == 1 ? locked[0] : string.Empty;
            }

            var parts = IdentifierPattern.Matches(match.Groups["table"].Value).Cast<Match>().Select(part => Unquote(part.Value)).ToList();
            var table = parts[parts.Count - 1];
            var schema = parts.Count >= 2 ? parts[parts.Count - 2] : string.Empty;
            if (schema.Length > 0)
            {
                return schema + "." + table;
            }

            var resolved = locked.FirstOrDefault(name => name.EndsWith("." + table, StringComparison.OrdinalIgnoreCase));
            return resolved ?? table;
        }

        private static string Unquote(string identifier)
        {
            if (identifier.Length >= 2 && identifier[0] == '[' && identifier[identifier.Length - 1] == ']')
            {
                return identifier.Substring(1, identifier.Length - 2).Replace("]]", "]");
            }

            if (identifier.Length >= 2 && identifier[0] == '"' && identifier[identifier.Length - 1] == '"')
            {
                return identifier.Substring(1, identifier.Length - 2);
            }

            return identifier;
        }

        private static string FormatDuration(TimeSpan duration)
        {
            return string.Format("{0}:{1:mm\\:ss}", (long)duration.TotalHours, duration);
        }

        private static string DescribeError(Exception exception)
        {
            var messages = new List<string>();
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (!messages.Contains(current.Message))
                {
                    messages.Add(current.Message);
                }
            }

            var text = string.Join(" ", messages);
            if (text.IndexOf("VIEW SERVER", StringComparison.OrdinalIgnoreCase) >= 0
                || text.IndexOf("permission", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "SQL Server denied access to the monitoring DMVs. Grant VIEW SERVER STATE (SQL Server 2019 and earlier) or VIEW SERVER PERFORMANCE STATE (SQL Server 2022+) to this login. Details: " + text;
            }

            return text;
        }

        private void OnGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        {
            // Right-click selects the row under the pointer, so the menu acts on that row.
            var element = e.OriginalSource as DependencyObject;
            while (element != null && !(element is DataGridRow))
            {
                element = VisualTreeHelper.GetParent(element);
            }

            if (element is DataGridRow row)
            {
                row.IsSelected = true;
                OperationsDataGrid.SelectedItem = row.Item;
            }

            // Remember the column under the pointer for Copy Cell.
            var cell = e.OriginalSource as DependencyObject;
            while (cell != null && !(cell is DataGridCell))
            {
                cell = VisualTreeHelper.GetParent(cell);
            }

            _contextColumn = (cell as DataGridCell)?.Column;
        }

        private void OnCopyCellClicked(object sender, RoutedEventArgs e)
        {
            CopyCell(_contextColumn ?? OperationsDataGrid.CurrentColumn);
        }

        private void OnCopyRowClicked(object sender, RoutedEventArgs e)
        {
            CopyRow(withHeaders: false);
        }

        private void OnCopyRowWithHeadersClicked(object sender, RoutedEventArgs e)
        {
            CopyRow(withHeaders: true);
        }

        private void OnGridCopyCanExecute(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = OperationsDataGrid.SelectedItem is IndexOperation;
            e.Handled = true;
        }

        /// <summary>Ctrl+C copies the current cell, matching Copy Cell in the menu.</summary>
        private void OnGridCopyExecuted(object sender, ExecutedRoutedEventArgs e)
        {
            CopyCell(OperationsDataGrid.CurrentColumn ?? _contextColumn);
            e.Handled = true;
        }

        private void CopyCell(DataGridColumn column)
        {
            if (!(OperationsDataGrid.SelectedItem is IndexOperation operation) || column == null || column == PlanColumn)
            {
                return;
            }

            SetClipboardText(GetCopyText(operation, column));
        }

        /// <summary>The row as tab-separated values (pastes into Excel as columns), optionally under a header line.</summary>
        private void CopyRow(bool withHeaders)
        {
            if (!(OperationsDataGrid.SelectedItem is IndexOperation operation))
            {
                return;
            }

            var columns = OperationsDataGrid.Columns
                .Where(column => column != PlanColumn && column.Visibility == Visibility.Visible)
                .OrderBy(column => column.DisplayIndex)
                .ToList();
            var values = string.Join("\t", columns.Select(column => ToSingleLine(GetCopyText(operation, column))));
            SetClipboardText(withHeaders
                ? string.Join("\t", columns.Select(column => column.Header as string ?? string.Empty)) + Environment.NewLine + values
                : values);
        }

        /// <summary>
        /// The value as shown in the grid, except Running Statement, which copies the full original statement.
        /// </summary>
        private string GetCopyText(IndexOperation operation, DataGridColumn column)
        {
            if (column == RunningStatementColumn)
            {
                return operation.RunningStatementFull ?? operation.RunningStatement ?? string.Empty;
            }

            var culture = OperationsDataGrid.Language.GetSpecificCulture();
            if (column == ProgressColumn)
            {
                return operation.PercentComplete.ToString("F1", culture) + "%";
            }

            if (!(column is DataGridBoundColumn bound) || !(bound.Binding is System.Windows.Data.Binding binding) || binding.Path == null)
            {
                return string.Empty;
            }

            var value = typeof(IndexOperation).GetProperty(binding.Path.Path)?.GetValue(operation);
            if (value == null)
            {
                return string.Empty;
            }

            var format = binding.StringFormat;
            if (string.IsNullOrEmpty(format))
            {
                return Convert.ToString(value, culture);
            }

            return string.Format(culture, format.Contains("{") ? format.Replace("{}", string.Empty) : "{0:" + format + "}", value);
        }

        private static string ToSingleLine(string text)
        {
            // Tabs and line breaks would split the value across Excel cells and rows.
            return Regex.Replace(text ?? string.Empty, @"[\t\r\n]+", " ").Trim();
        }

        private void SetClipboardText(string text)
        {
            // The clipboard can be briefly held by another application.
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Clipboard.SetText(text ?? string.Empty);
                    return;
                }
                catch (System.Runtime.InteropServices.COMException) when (attempt < 4)
                {
                    System.Threading.Thread.Sleep(50);
                }
                catch (System.Runtime.InteropServices.COMException exception)
                {
                    ShowError("Unable to copy to the clipboard: " + exception.Message);
                }
            }
        }

        private void OnGridContextMenuOpening(object sender, ContextMenuEventArgs e)
        {
            var hasRow = OperationsDataGrid.SelectedItem is IndexOperation;
            ShowInActivityMonitorMenuItem.IsEnabled = hasRow;
            CopyCellMenuItem.IsEnabled = hasRow && _contextColumn != null && _contextColumn != PlanColumn;
            CopyRowMenuItem.IsEnabled = hasRow;
            CopyRowWithHeadersMenuItem.IsEnabled = hasRow;
        }

        /// <summary>
        /// Opens the session's plan in an SSMS tab and keeps it current: after every monitor refresh (so at the
        /// Auto-Refresh interval, or on Refresh Now when it is Manual) the tab is replaced with a fresh snapshot.
        /// The plan comes from sys.dm_exec_query_statistics_xml, which carries the rows each operator has produced
        /// so far. SSMS's own Live Query Statistics view cannot show index builds: it loads the plan from the plan
        /// cache, where index build plans are never stored.
        /// </summary>
        private void OnOpenPlanClicked(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (!((sender as FrameworkElement)?.DataContext is IndexOperation operation))
            {
                return;
            }

            var target = FindServer(operation.Server);
            if (target?.Connection == null)
            {
                ShowError("Could not find " + operation.Server + " in Object Explorer. Refresh and try again.");
                return;
            }

            var tab = _planTabs.FirstOrDefault(candidate => candidate.Matches(operation));
            if (tab == null)
            {
                tab = new PlanTab(operation);
                _planTabs.Add(tab);
            }

            var button = sender as Button;
            if (button != null)
            {
                button.IsEnabled = false;
            }

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                try
                {
                    await ShowPlanAsync(target, tab, activate: true);
                }
                finally
                {
                    await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                    if (button != null)
                    {
                        button.IsEnabled = true;
                    }
                }
            });
        }

        /// <summary>Replaces every open plan tab with a fresh snapshot; called after each monitor refresh.</summary>
        private async Task RefreshPlanTabsAsync()
        {
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (_refreshingPlans || _planTabs.Count == 0)
            {
                return;
            }

            _refreshingPlans = true;
            try
            {
                var dte = Package.GetGlobalService(typeof(SDTE)) as EnvDTE.DTE;
                foreach (var tab in _planTabs.ToList())
                {
                    // Stop following a tab the user closed, or a build that is no longer running.
                    if (dte == null || FindPlanWindows(dte, tab.Path).Count == 0)
                    {
                        _planTabs.Remove(tab);
                        continue;
                    }

                    var target = FindServer(tab.Server);
                    if (target?.Connection == null || !_operations.Any(tab.Matches))
                    {
                        _planTabs.Remove(tab);
                        continue;
                    }

                    await ShowPlanAsync(target, tab, activate: false);
                }
            }
            finally
            {
                _refreshingPlans = false;
            }
        }

        private async Task ShowPlanAsync(ServerTarget target, PlanTab tab, bool activate)
        {
            try
            {
                var plan = await Task.Run(() => QueryPlan(target, tab.Spid));
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                if (string.IsNullOrEmpty(plan))
                {
                    _planTabs.Remove(tab);
                    if (activate)
                    {
                        ShowActivityMonitorNotice("No execution plan is available for session " + tab.Spid + " on " + tab.Server + "; the statement may have finished.");
                    }

                    return;
                }

                OpenPlan(plan, tab.Path, activate);
            }
            catch (Exception exception)
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                ShowActivityMonitorNotice("Unable to " + (activate ? "open" : "refresh") + " the plan for session " + tab.Spid + ": " + exception.Message);
                if (activate)
                {
                    _planTabs.Remove(tab);
                }
            }
        }

        private ServerTarget FindServer(string server)
        {
            return _servers.FirstOrDefault(candidate => string.Equals(candidate.DisplayName, server, StringComparison.OrdinalIgnoreCase));
        }

        private static string QueryPlan(ServerTarget server, int spid)
        {
            var query = @"
SELECT TOP (1) COALESCE(CONVERT(nvarchar(max), live.query_plan), CONVERT(nvarchar(max), cached.query_plan)) AS QueryPlan
FROM sys.dm_exec_requests AS r
OUTER APPLY sys.dm_exec_query_statistics_xml(r.session_id) AS live
OUTER APPLY sys.dm_exec_query_plan(r.plan_handle) AS cached
WHERE r.session_id = " + spid.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";";

            ServerConnection connection = null;
            try
            {
                var connectionInfo = (SqlConnectionInfo)server.Connection.Copy();
                connectionInfo.ApplicationName = ApplicationName;
                connectionInfo.QueryTimeout = 60;
                connection = new ServerConnection(connectionInfo);
                var data = connection.ExecuteWithResults(query);
                if (data.Tables.Count == 0 || data.Tables[0].Rows.Count == 0 || data.Tables[0].Rows[0].IsNull(0))
                {
                    return null;
                }

                return (string)data.Tables[0].Rows[0][0];
            }
            finally
            {
                try
                {
                    connection?.Disconnect();
                }
                catch
                {
                    // Closing the plan connection must not hide the plan.
                }
            }
        }

        /// <summary>
        /// Writes the plan to the tab's file and opens it, closing the previous snapshot first. When refreshing,
        /// the window the user was in is activated again so the refresh does not take focus.
        /// </summary>
        private static void OpenPlan(string plan, string path, bool activate)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var dte = Package.GetGlobalService(typeof(SDTE)) as EnvDTE.DTE;
            if (dte == null)
            {
                throw new InvalidOperationException("SSMS did not provide its automation service.");
            }

            var openWindows = FindPlanWindows(dte, path);
            EnvDTE.Window previous = null;
            try
            {
                previous = dte.ActiveWindow;
            }
            catch
            {
                // No active window.
            }

            var wasActive = previous != null && openWindows.Any(window => ReferenceEquals(window, previous) || SameWindow(window, previous));
            foreach (var window in openWindows)
            {
                try
                {
                    window.Close(EnvDTE.vsSaveChanges.vsSaveChangesNo);
                }
                catch
                {
                    // Already closed.
                }
            }

            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            System.IO.File.WriteAllText(path, plan, new System.Text.UTF8Encoding(false));
            dte.ItemOperations.OpenFile(path);

            if (!activate && !wasActive && previous != null)
            {
                try
                {
                    previous.Activate();
                }
                catch
                {
                    // The previous window is gone.
                }
            }
        }

        private static bool SameWindow(EnvDTE.Window first, EnvDTE.Window second)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                return first.Document != null && second.Document != null
                    && string.Equals(first.Document.FullName, second.Document.FullName, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static List<EnvDTE.Window> FindPlanWindows(EnvDTE.DTE dte, string path)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var fileName = System.IO.Path.GetFileName(path);
            var found = new List<EnvDTE.Window>();
            foreach (EnvDTE.Window window in dte.Windows)
            {
                try
                {
                    var document = window.Document;
                    if (document != null
                        ? string.Equals(document.FullName, path, StringComparison.OrdinalIgnoreCase)
                        : (window.Caption ?? string.Empty).TrimEnd('*', ' ').Equals(fileName, StringComparison.OrdinalIgnoreCase))
                    {
                        found.Add(window);
                    }
                }
                catch
                {
                    // Some tool windows throw from Document; they are never plan tabs.
                }
            }

            return found;
        }

        /// <summary>A plan tab being kept current: one per index build (server, session and start time).</summary>
        private sealed class PlanTab
        {
            public PlanTab(IndexOperation operation)
            {
                Server = operation.Server;
                Spid = operation.Spid;
                StartTime = operation.StartTime;
                var server = Regex.Replace(operation.Server ?? "server", @"[^\w.-]+", "_");
                Path = System.IO.Path.Combine(
                    System.IO.Path.GetTempPath(),
                    "IndexDDLMonitor",
                    string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}_SPID{1}_{2:yyyyMMdd_HHmmss}.sqlplan", server, Spid, StartTime));
            }

            public string Server { get; }

            public int Spid { get; }

            public DateTime StartTime { get; }

            public string Path { get; }

            public bool Matches(IndexOperation operation)
            {
                return operation.Spid == Spid && operation.StartTime == StartTime
                    && string.Equals(operation.Server, Server, StringComparison.OrdinalIgnoreCase);
            }
        }

        private void OnShowInActivityMonitorClicked(object sender, RoutedEventArgs e)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            if (!(OperationsDataGrid.SelectedItem is IndexOperation operation))
            {
                return;
            }

            try
            {
                var target = _servers.FirstOrDefault(server => string.Equals(server.DisplayName, operation.Server, StringComparison.OrdinalIgnoreCase));
                if (target?.Tree == null || target.Node == null || target.Node.TreeView == null)
                {
                    ShowError("Could not find " + operation.Server + " in Object Explorer. Refresh and try again.");
                    return;
                }

                // Activity Monitor opens for the server selected in Object Explorer, like its context-menu entry.
                target.Tree.SelectedNode = target.Node;
                ActivateObjectExplorer(target.Tree);

                var shell = Package.GetGlobalService(typeof(SVsUIShell)) as IVsUIShell;
                if (shell == null)
                {
                    ShowError("The SSMS shell service is unavailable.");
                    return;
                }

                var commandSet = ActivityMonitorCommandSet;
                object argument = null;
                Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(
                    shell.PostExecCommand(ref commandSet, ActivityMonitorCommandId, 0, ref argument));

                _activityMonitorNotice = null;
                FocusActivityMonitorOnSession(shell, operation.Server, operation.Spid);
            }
            catch (Exception exception)
            {
                ShowError("Unable to open Activity Monitor: " + exception.Message);
            }
        }

        /// <summary>
        /// Activity Monitor opens asynchronously and loads its data in the background, so this polls until
        /// its window for the server exists, expands the Processes section and selects the session's row.
        /// Activity Monitor has no public API for this; its WinForms controls are driven by reflection.
        /// </summary>
        private void FocusActivityMonitorOnSession(IVsUIShell shell, string server, int spid)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var deadline = DateTime.UtcNow.AddSeconds(30);
            var expanded = false;
            var status = "Activity Monitor window not found yet";
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            timer.Tick += (sender, args) =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                try
                {
                    var monitorControl = FindActivityMonitorControl(shell, server, out var searchNote);
                    if (monitorControl == null)
                    {
                        status = "Activity Monitor window not found (" + searchNote + ")";
                    }
                    else
                    {
                        // Each section is a ToolStripContainer: the widget sits in ContentPanel.Tag and only its grid
                        // panel is in the control tree; the expand button sits in TopToolStripPanel.Tag.
                        var processes = FindControl(monitorControl, IsProcessesSection) as WinForms.ToolStripContainer;
                        if (processes == null)
                        {
                            status = "Processes section not found in " + monitorControl.GetType().FullName;
                        }
                        else
                        {
                            if (!expanded)
                            {
                                expanded = ExpandSection(monitorControl, processes, out var expandNote);
                                status = expandNote;
                            }

                            var grid = FindControl(processes.ContentPanel, control => control is WinForms.DataGridView) as WinForms.DataGridView;
                            if (grid == null)
                            {
                                status = "Processes grid not found";
                            }
                            else if (grid.Rows.Count == 0)
                            {
                                status = "Processes grid has no rows yet";
                            }
                            else if (FocusSessionRow(grid, spid, out var focusNote))
                            {
                                timer.Stop();
                                if (focusNote != null)
                                {
                                    ShowActivityMonitorNotice("Activity Monitor: " + focusNote);
                                }

                                return;
                            }
                            else
                            {
                                status = focusNote;
                            }
                        }
                    }
                }
                catch (Exception exception)
                {
                    timer.Stop();
                    var inner = exception is TargetInvocationException && exception.InnerException != null ? exception.InnerException : exception;
                    ShowActivityMonitorNotice("Activity Monitor opened, but focusing session " + spid + " failed: " + inner.GetType().Name + ": " + inner.Message);
                    return;
                }

                if (DateTime.UtcNow > deadline)
                {
                    timer.Stop();
                    ShowActivityMonitorNotice("Activity Monitor opened, but session " + spid + " could not be focused: " + status + ".");
                }
            };
            timer.Start();
        }

        /// <summary>
        /// Finds the Activity Monitor control for the server. SSMS can host it as a tool window or in the document
        /// well, so both are searched; a frame matches by its view type or by an "Activity Monitor" caption.
        /// </summary>
        private static WinForms.Control FindActivityMonitorControl(IVsUIShell shell, string server, out string note)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var seen = new List<string>();
            foreach (var frame in EnumerateFrames(shell))
            {
                frame.GetProperty((int)__VSFPROPID.VSFPROPID_Caption, out var captionValue);
                var caption = captionValue as string ?? string.Empty;
                frame.GetProperty((int)__VSFPROPID.VSFPROPID_DocView, out var view);

                var viewType = view?.GetType().FullName ?? "(no view)";
                var isActivityMonitor = viewType.IndexOf("ResourceMonitor", StringComparison.OrdinalIgnoreCase) >= 0
                    || caption.IndexOf("Activity Monitor", StringComparison.OrdinalIgnoreCase) >= 0;
                if (!isActivityMonitor)
                {
                    continue;
                }

                seen.Add("'" + caption + "' " + viewType);
                if (caption.Length > 0 && caption.IndexOf(server, StringComparison.OrdinalIgnoreCase) < 0)
                {
                    continue;
                }

                var control = GetHostedControl(view);
                if (control != null)
                {
                    var monitor = control.GetType().FullName == ActivityMonitorControlTypeName
                        ? control
                        : FindControl(control, candidate => candidate.GetType().FullName == ActivityMonitorControlTypeName) ?? control;
                    note = null;
                    return monitor;
                }
            }

            note = seen.Count == 0 ? "no Activity Monitor frame" : "frames: " + string.Join("; ", seen);
            return null;
        }

        private static IEnumerable<IVsWindowFrame> EnumerateFrames(IVsUIShell shell)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var enumerators = new List<IEnumWindowFrames>();
            if (Microsoft.VisualStudio.ErrorHandler.Succeeded(shell.GetToolWindowEnum(out var tools)) && tools != null)
            {
                enumerators.Add(tools);
            }

            if (Microsoft.VisualStudio.ErrorHandler.Succeeded(shell.GetDocumentWindowEnum(out var documents)) && documents != null)
            {
                enumerators.Add(documents);
            }

            var frames = new List<IVsWindowFrame>();
            foreach (var enumerator in enumerators)
            {
                var frame = new IVsWindowFrame[1];
                while (enumerator.Next(1, frame, out var fetched) == Microsoft.VisualStudio.VSConstants.S_OK && fetched == 1)
                {
                    frames.Add(frame[0]);
                }
            }

            return frames;
        }

        private static WinForms.Control GetHostedControl(object view)
        {
            if (view == null)
            {
                return null;
            }

            if (view is WinForms.Control direct)
            {
                return direct;
            }

            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            for (var type = view.GetType(); type != null; type = type.BaseType)
            {
                foreach (var field in type.GetFields(flags | BindingFlags.DeclaredOnly))
                {
                    if (typeof(WinForms.Control).IsAssignableFrom(field.FieldType) && field.GetValue(view) is WinForms.Control fieldControl)
                    {
                        return fieldControl;
                    }
                }
            }

            foreach (var name in new[] { "Window", "Content" })
            {
                try
                {
                    if (view.GetType().GetProperty(name, flags)?.GetValue(view) is WinForms.Control propertyControl)
                    {
                        return propertyControl;
                    }
                }
                catch
                {
                    // Some panes throw from these properties before they are sited.
                }
            }

            return null;
        }

        private static WinForms.Control FindControl(WinForms.Control root, Func<WinForms.Control, bool> match)
        {
            foreach (WinForms.Control child in root.Controls)
            {
                if (match(child))
                {
                    return child;
                }

                var found = FindControl(child, match);
                if (found != null)
                {
                    return found;
                }
            }

            return null;
        }

        /// <summary>The Processes section: by its widget type, or by its caption when the widget type differs.</summary>
        private static bool IsProcessesSection(WinForms.Control control)
        {
            if (!(control is WinForms.ToolStripContainer section))
            {
                return false;
            }

            if (section.ContentPanel.Tag?.GetType().FullName == ProcessesWidgetTypeName)
            {
                return true;
            }

            return section.TopToolStripPanel.Controls.OfType<WinForms.ToolStrip>()
                .SelectMany(strip => strip.Items.Cast<WinForms.ToolStripItem>())
                .Any(item => !(item is WinForms.ToolStripButton) && string.Equals(item.Text?.Trim(), "Processes", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>Expands an Activity Monitor section with its own routine, as its caption button does.</summary>
        private static bool ExpandSection(WinForms.Control monitorControl, WinForms.ToolStripContainer section, out string note)
        {
            if (!section.ContentPanel.Visible)
            {
                var toggle = section.TopToolStripPanel.Tag as WinForms.ToolStripItem
                    ?? section.TopToolStripPanel.Controls.OfType<WinForms.ToolStrip>()
                        .SelectMany(strip => strip.Items.Cast<WinForms.ToolStripItem>())
                        .OfType<WinForms.ToolStripButton>()
                        .FirstOrDefault();
                if (toggle == null)
                {
                    note = "Processes expand button not found";
                    return false;
                }

                var expand = monitorControl.GetType()
                    .GetMethods(BindingFlags.Instance | BindingFlags.NonPublic)
                    .FirstOrDefault(method => method.Name == "ExpandCollapse" && method.GetParameters().Length == 3
                        && method.GetParameters()[0].ParameterType.IsInstanceOfType(toggle)
                        && method.GetParameters()[1].ParameterType.IsInstanceOfType(section));
                if (expand != null)
                {
                    expand.Invoke(monitorControl, new object[] { toggle, section, true });
                }
                else
                {
                    // Fall back to the caption button's own click handler.
                    toggle.PerformClick();
                }

                if (!section.ContentPanel.Visible)
                {
                    note = "Processes section did not expand";
                    return false;
                }
            }

            for (var parent = section.Parent; parent != null && parent != monitorControl.Parent; parent = parent.Parent)
            {
                if (parent is WinForms.ScrollableControl scrollable && scrollable.AutoScroll)
                {
                    scrollable.ScrollControlIntoView(section);
                    break;
                }
            }

            note = "Processes section expanded";
            return true;
        }

        /// <summary>Selects the session's row and scrolls it into view, keeping every other session listed.</summary>
        private static bool FocusSessionRow(WinForms.DataGridView grid, int spid, out string note)
        {
            note = null;
            var column = grid.Columns.Cast<WinForms.DataGridViewColumn>()
                .FirstOrDefault(candidate => string.Equals(candidate.HeaderText?.Trim(), "Session ID", StringComparison.OrdinalIgnoreCase));
            if (column == null)
            {
                note = "no Session ID column (columns: " + string.Join(", ", grid.Columns.Cast<WinForms.DataGridViewColumn>().Select(candidate => candidate.HeaderText)) + ")";
                return false;
            }

            var key = spid.ToString(System.Globalization.CultureInfo.InvariantCulture);
            WinForms.DataGridViewRow row = FindSessionRow(grid, column, key);
            if (row == null)
            {
                // The session may not be in this snapshot yet; try again on the next tick.
                note = "session " + key + " not in the Processes list (" + grid.Rows.Count + " rows)";
                return false;
            }

            if (row.Index >= 0 && row.Index < grid.Rows.Count)
            {
                grid.ClearSelection();
                row.Selected = true;
                grid.CurrentCell = row.Cells[column.Index];
                grid.FirstDisplayedScrollingRowIndex = row.Index;
                grid.Focus();
            }

            return true;
        }

        private static WinForms.DataGridViewRow FindSessionRow(WinForms.DataGridView grid, WinForms.DataGridViewColumn column, string key)
        {
            return grid.Rows.Cast<WinForms.DataGridViewRow>()
                .FirstOrDefault(candidate => !candidate.IsNewRow
                    && string.Equals(Convert.ToString(candidate.Cells[column.Index].Value, System.Globalization.CultureInfo.InvariantCulture)?.Trim(), key, StringComparison.Ordinal));
        }

        private static void ActivateObjectExplorer(WinForms.TreeView tree)
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var dte = Package.GetGlobalService(typeof(SDTE)) as EnvDTE.DTE;
            if (dte != null)
            {
                foreach (EnvDTE.Window window in dte.Windows)
                {
                    string caption;
                    try
                    {
                        caption = window.Caption;
                    }
                    catch
                    {
                        continue;
                    }

                    if (caption != null && caption.StartsWith("Object Explorer", StringComparison.OrdinalIgnoreCase))
                    {
                        window.Activate();
                        break;
                    }
                }
            }

            tree.Focus();
        }

        /// <summary>Shows an Activity Monitor message that survives the next auto-refreshes for a minute.</summary>
        private void ShowActivityMonitorNotice(string message)
        {
            _activityMonitorNotice = message;
            _activityMonitorNoticeUntil = DateTime.UtcNow.AddMinutes(1);
            ShowWarning(message);
        }

        private void ShowError(string message)
        {
            NoticeBorder.Background = new SolidColorBrush(Color.FromRgb(255, 232, 232));
            NoticeBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(190, 65, 65));
            NoticeTextBlock.Text = message;
            NoticeBorder.Visibility = Visibility.Visible;
        }

        private void ShowWarning(string message)
        {
            NoticeBorder.Background = new SolidColorBrush(Color.FromRgb(255, 248, 220));
            NoticeBorder.BorderBrush = new SolidColorBrush(Color.FromRgb(224, 181, 75));
            NoticeTextBlock.Text = message;
            NoticeBorder.Visibility = Visibility.Visible;
        }

        private void ClearNotice()
        {
            NoticeBorder.Visibility = Visibility.Collapsed;
            NoticeTextBlock.Text = string.Empty;
        }

        private sealed class ServerTarget
        {
            public string DisplayName { get; set; }
            public SqlConnectionInfo Connection { get; set; }
            public WinForms.TreeView Tree { get; set; }
            public WinForms.TreeNode Node { get; set; }
        }

        private sealed class ServerResult
        {
            public string Server { get; set; }
            public List<IndexOperation> Operations { get; } = new List<IndexOperation>();
            public Exception Error { get; set; }
        }
    }

    internal sealed class IndexOperation
    {
        public string Server { get; set; }
        public int Spid { get; set; }
        public string DatabaseName { get; set; }
        public string LoginName { get; set; }
        public string HostName { get; set; }
        public string ProgramName { get; set; }
        public string TableName { get; set; }
        public bool TableNeedsSchema { get; set; }
        public string IndexName { get; set; }
        public string CurrentStep { get; set; }
        public int? StepNumber { get; set; }
        public int? StepCount { get; set; }
        public long? RowsProcessed { get; set; }
        public long? EstimatedTotalRows { get; set; }
        public double PercentComplete { get; set; }
        public DateTime StartTime { get; set; }
        public string ElapsedTime { get; set; }
        public string EstimatedRemainingTime { get; set; }
        public DateTime? EstimatedEndTime { get; set; }
        public string Blocking { get; set; }
        public string BlockingDetails { get; set; }
        public string Blocked { get; set; }
        public string BlockedDetails { get; set; }
        public int? Dop { get; set; }
        public string RunningStatement { get; set; }
        public string RunningStatementFull { get; set; }
        public bool HasProfileData { get; set; }
        public bool IsReorganize { get; set; }
        public string Online { get; set; }
        public string OnlineDetails { get; set; }
        public string Operation { get; set; }
        public string IndexType { get; set; }
        public string Unique { get; set; }
        public string UniqueDetails { get; set; }
        public string Resumable { get; set; }
        public string ResumableDetails { get; set; }
        public string Partition { get; set; }
        public string Options { get; set; }
        public long? LogBytesUsed { get; set; }
        public string LogUsed { get; set; }
    }
}
