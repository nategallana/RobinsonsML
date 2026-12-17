using RobinsonMallLinkingWBOX.Models;
using System;
using System.Collections.Generic;
using System.Data.SQLite;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using System.Xml.Linq;

namespace RobinsonMallLinkingWBOX.Helpers
{
    /// <summary>
    /// High-speed, non-destructive Cloud XML synchronization engine for Robinsons Mall Linking.
    /// Supports mixed flat and dated subdirectory layouts, WAL batched SQLite writes (50-file batches),
    /// 6-layer deduplication with chronological timestamp guard, XMLOut fallback mode,
    /// historical ProcessedFiles registration/import, and progress notifications every 50 transactions.
    /// Preserves exact Robinsons XML-to-SQLite mapping so POS Z-Reading and 30-line EOD calculations stay identical.
    /// </summary>
    public class CloudXmlSyncEngine : IDisposable
    {
        private const int BatchCommitSize = 50;
        private const int NotificationMilestone = 50;
        private const int MaxCorruptRetries = 3;
        private const int WatcherBufferBytes = 65536; // 64 KB to prevent burst drops
        private const int DebounceMs = 500;
        private const int SafetySweepIntervalMs = 60000; // 60 seconds

        private static CloudXmlSyncEngine _instance;
        private static readonly object _instanceLock = new object();

        public static CloudXmlSyncEngine Instance
        {
            get
            {
                if (_instance == null)
                {
                    lock (_instanceLock)
                    {
                        if (_instance == null)
                        {
                            _instance = new CloudXmlSyncEngine();
                        }
                    }
                }
                return _instance;
            }
        }

        private string _databaseFilePath;
        private string _cloudXmlPath;
        private string _fallbackXmlOutPath;
        private bool _useCloudXml;

        private string _activeWatchPath;
        private bool _isCloudMode;
        private bool _historicalImportDone;

        private FileSystemWatcher _watcher;
        private System.Threading.Timer _debounceTimer;
        private System.Threading.Timer _safetySweepTimer;
        private readonly SemaphoreSlim _syncLock = new SemaphoreSlim(1, 1);
        private readonly object _watcherLock = new object();
        private readonly object _logLock = new object();

        private Action<string, string, ToolTipIcon> _balloonCallback;
        private Action<string> _statusCallback;

        private int _totalTrackedCount;
        private DateTime? _lastSyncTime;

        private static readonly HashSet<string> ExcludedFolderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Send File",
            "Pending File",
            ".git",
            "$RECYCLE.BIN",
            "System Volume Information"
        };

        private static readonly Regex FolderDateRegex = new Regex(
            @"(?:^|[^0-9])(20[0-9]{2})[-_]?([01][0-9])[-_]?([0-3][0-9])(?:[^0-9]|$)",
            RegexOptions.Compiled);

        private CloudXmlSyncEngine()
        {
        }

        public bool IsCloudMode => _isCloudMode;
        public string ActiveWatchPath => _activeWatchPath;
        public string ActiveModeLabel => _isCloudMode ? "Cloud XML" : "XMLOut (Fallback)";
        public int TotalTrackedCount => _totalTrackedCount;
        public DateTime? LastSyncTime => _lastSyncTime;

        public void Configure(
            string databaseFilePath,
            string cloudXmlPath,
            string fallbackXmlOutPath,
            bool useCloudXml,
            Action<string, string, ToolTipIcon> balloonCallback = null,
            Action<string> statusCallback = null)
        {
            string newFallback = fallbackXmlOutPath?.Trim() ?? string.Empty;
            if (!string.Equals(_fallbackXmlOutPath, newFallback, StringComparison.OrdinalIgnoreCase))
            {
                _historicalImportDone = false;
            }

            _databaseFilePath = databaseFilePath?.Trim();
            _cloudXmlPath = cloudXmlPath?.Trim() ?? string.Empty;
            _fallbackXmlOutPath = newFallback;
            _useCloudXml = useCloudXml;

            if (balloonCallback != null) _balloonCallback = balloonCallback;
            if (statusCallback != null) _statusCallback = statusCallback;

            ResolveActiveSource(out _activeWatchPath, out _isCloudMode);
            EnsureDatabaseReady();
            UpdateStatus($"{ActiveModeLabel}: Ready ({_totalTrackedCount} synced)");
        }

        public bool ResolveActiveSource(out string activePath, out bool isCloudMode)
        {
            // Cloud XML takes exclusive priority when enabled and available.
            if (_useCloudXml && !string.IsNullOrWhiteSpace(_cloudXmlPath) && Directory.Exists(_cloudXmlPath))
            {
                activePath = _cloudXmlPath;
                isCloudMode = true;
                return true;
            }

            // Fallback to XMLOut only when Cloud XML is not configured/enabled or unavailable.
            if (!string.IsNullOrWhiteSpace(_fallbackXmlOutPath))
            {
                activePath = _fallbackXmlOutPath;
                isCloudMode = false;
                return Directory.Exists(_fallbackXmlOutPath);
            }

            activePath = string.Empty;
            isCloudMode = false;
            return false;
        }

        public void StartWatcher()
        {
            lock (_watcherLock)
            {
                StopWatcherInternal();

                ResolveActiveSource(out _activeWatchPath, out _isCloudMode);

                // Always start the 60-second safety sweep timer so missed events or reconnected
                // local sync directories are picked up automatically.
                _safetySweepTimer = new System.Threading.Timer(
                    SafetySweepCallback,
                    null,
                    SafetySweepIntervalMs,
                    SafetySweepIntervalMs);

                if (string.IsNullOrWhiteSpace(_activeWatchPath) || !Directory.Exists(_activeWatchPath))
                {
                    LogInfo($"Active XML directory does not exist yet: '{_activeWatchPath}'. Waiting for safety sweep.");
                    UpdateStatus($"{ActiveModeLabel}: Waiting for folder");
                    return;
                }

                StartFileSystemWatcherForPath(_activeWatchPath, _isCloudMode);
            }
        }

        private void StartFileSystemWatcherForPath(string path, bool isCloudMode)
        {
            try
            {
                var watcher = new FileSystemWatcher(path)
                {
                    Filter = "*.xml",
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite | NotifyFilters.Size,
                    IncludeSubdirectories = isCloudMode, // Recursive for Cloud XML (flat + dated folders); top-level only for XMLOut fallback
                    InternalBufferSize = WatcherBufferBytes,
                    EnableRaisingEvents = true
                };

                watcher.Created += OnXmlFileEvent;
                watcher.Changed += OnXmlFileEvent;
                watcher.Renamed += OnXmlFileRenamed;
                watcher.Error += OnWatcherError;

                _watcher = watcher;
                LogInfo($"FileSystemWatcher started ({(isCloudMode ? "Cloud XML - Recursive" : "XMLOut Fallback - TopOnly")}) on: '{path}'");
            }
            catch (Exception ex)
            {
                LogError($"Failed to start FileSystemWatcher on '{path}': {ex.Message}", ex);
            }
        }

        public void StopWatcher()
        {
            lock (_watcherLock)
            {
                StopWatcherInternal();
            }
        }

        private void StopWatcherInternal()
        {
            try
            {
                if (_watcher != null)
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Created -= OnXmlFileEvent;
                    _watcher.Changed -= OnXmlFileEvent;
                    _watcher.Renamed -= OnXmlFileRenamed;
                    _watcher.Error -= OnWatcherError;
                    _watcher.Dispose();
                    _watcher = null;
                }
            }
            catch { }

            try
            {
                _debounceTimer?.Dispose();
                _debounceTimer = null;
            }
            catch { }

            try
            {
                _safetySweepTimer?.Dispose();
                _safetySweepTimer = null;
            }
            catch { }
        }

        private void OnXmlFileEvent(object sender, FileSystemEventArgs e)
        {
            if (IsRelevantXmlPath(e.FullPath))
            {
                TriggerDebouncedSync();
            }
        }

        private void OnXmlFileRenamed(object sender, RenamedEventArgs e)
        {
            // Cloud sync clients (OneDrive, Syncthing, CloudAgent) often download to a .tmp file and rename to .xml
            if (IsRelevantXmlPath(e.FullPath))
            {
                TriggerDebouncedSync();
            }
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            LogError($"FileSystemWatcher buffer/runtime error: {e.GetException()?.Message}. Restarting watcher & scheduling sweep.");
            try
            {
                lock (_watcherLock)
                {
                    if (_watcher != null)
                    {
                        try { _watcher.Dispose(); } catch { }
                        _watcher = null;
                    }
                    if (!string.IsNullOrWhiteSpace(_activeWatchPath) && Directory.Exists(_activeWatchPath))
                    {
                        StartFileSystemWatcherForPath(_activeWatchPath, _isCloudMode);
                    }
                }
            }
            catch { }

            TriggerDebouncedSync();
        }

        private bool IsRelevantXmlPath(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return false;
            if (!Path.GetExtension(fullPath).Equals(".xml", StringComparison.OrdinalIgnoreCase)) return false;

            // Ignore temporary or output system folders
            try
            {
                string dir = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    string[] parts = dir.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    foreach (string part in parts)
                    {
                        if (ExcludedFolderNames.Contains(part))
                            return false;
                        if (!_isCloudMode && part.Equals("ProcessedFiles", StringComparison.OrdinalIgnoreCase))
                            return false;
                    }
                }
            }
            catch { }

            return true;
        }

        private void TriggerDebouncedSync()
        {
            lock (_watcherLock)
            {
                try
                {
                    if (_debounceTimer == null)
                    {
                        _debounceTimer = new System.Threading.Timer(DebounceCallback, null, DebounceMs, Timeout.Infinite);
                    }
                    else
                    {
                        _debounceTimer.Change(DebounceMs, Timeout.Infinite);
                    }
                }
                catch { }
            }
        }

        private void DebounceCallback(object state)
        {
            try
            {
                SyncNow(userInitiated: false);
            }
            catch (Exception ex)
            {
                LogError($"Debounced sync error: {ex.Message}", ex);
            }
        }

        private void SafetySweepCallback(object state)
        {
            try
            {
                // Re-evaluate source in case Cloud XML local sync folder just came online
                ResolveActiveSource(out string newPath, out bool newCloudMode);
                if (!string.Equals(newPath, _activeWatchPath, StringComparison.OrdinalIgnoreCase) || newCloudMode != _isCloudMode || _watcher == null)
                {
                    lock (_watcherLock)
                    {
                        _activeWatchPath = newPath;
                        _isCloudMode = newCloudMode;
                        if (_watcher != null)
                        {
                            try { _watcher.Dispose(); } catch { }
                            _watcher = null;
                        }
                        if (!string.IsNullOrWhiteSpace(_activeWatchPath) && Directory.Exists(_activeWatchPath))
                        {
                            StartFileSystemWatcherForPath(_activeWatchPath, _isCloudMode);
                        }
                    }
                }

                SyncNow(userInitiated: false);
            }
            catch (Exception ex)
            {
                LogError($"Safety sweep error: {ex.Message}", ex);
            }
        }

        public Task<int> SyncNowAsync(bool userInitiated = false)
        {
            return Task.Run(() => SyncNow(userInitiated));
        }

        /// <summary>
        /// Imports and registers existing historical XML files inside XMLOut\ProcessedFiles.
        /// Orders already present in RobinsonTemp.db are registered in processed_files without altering/duplicating rows;
        /// missing orders are ingested cleanly in chronological order with 50-transaction batched commits and notifications.
        /// </summary>
        public int ImportHistoricalProcessedFiles(string xmlOutPath = null, bool forceRescan = false)
        {
            if (_historicalImportDone && !forceRescan) return 0;

            string baseXmlOut = !string.IsNullOrWhiteSpace(xmlOutPath) ? xmlOutPath.Trim() : _fallbackXmlOutPath;
            if (string.IsNullOrWhiteSpace(baseXmlOut)) return 0;

            string processedFolder = Path.Combine(baseXmlOut, "ProcessedFiles");
            if (!Directory.Exists(processedFolder))
            {
                _historicalImportDone = true;
                return 0;
            }

            _syncLock.Wait();
            try
            {
                if (string.IsNullOrWhiteSpace(_databaseFilePath)) return 0;

                using (var conn = OpenConnection())
                {
                    EnsureSchemaAndPragmas(conn);

                    var state = LoadTrackingState(conn);
                    var rawFiles = SafeEnumerateXmlFiles(processedFolder, recursive: true);
                    if (rawFiles.Count == 0)
                    {
                        _historicalImportDone = true;
                        return 0;
                    }

                    // Filter out files already tracked in processed_files
                    var pending = rawFiles
                        .Where(f => !IsAlreadyTracked(f, processedFolder, state))
                        .OrderBy(f => GetFileSortTimestamp(f))
                        .ThenBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (pending.Count == 0)
                    {
                        _historicalImportDone = true;
                        RefreshTotalTrackedCount(conn);
                        return 0;
                    }

                    LogInfo($"[Historical Import] Scanning {pending.Count} file(s) from '{processedFolder}'...");
                    UpdateStatus($"Historical Import: Scanning {pending.Count} file(s)...");

                    // Snapshot orders & voids already in DB BEFORE this historical run (date-scoped) so pre-existing rows are untouched
                    var preExistingOrders = LoadPreExistingOrderKeys(conn);
                    var preExistingVoids = LoadPreExistingVoidKeys(conn);

                    int syncedCount = 0;
                    int registeredOnlyCount = 0;
                    int batchCounter = 0;

                    SQLiteTransaction trans = conn.BeginTransaction();
                    try
                    {
                        foreach (string filePath in pending)
                        {
                            string fileName = Path.GetFileName(filePath);
                            if (string.IsNullOrEmpty(fileName)) continue;

                            string fileKey = GetTrackingKey(filePath, processedFolder);
                            string fileTs = GetFileSortTimestamp(filePath);

                            if (IsIgnoredNonSalesFile(fileName))
                            {
                                RecordProcessedFile(conn, trans, fileKey, fileName, "IGNORED", "SUCCESS", "", "", fileTs, 0);
                                state.ProcessedKeys.Add(fileKey);
                                batchCounter++;
                            }
                            else
                            {
                                string content = ReadXmlWithRetry(filePath, out bool isLocked);
                                if (isLocked || string.IsNullOrWhiteSpace(content))
                                {
                                    continue;
                                }

                                ProcessFileOutcome outcome = ProcessHistoricalSingleXml(
                                    conn, trans, filePath, fileKey, fileName, fileTs, content,
                                    state, preExistingOrders, preExistingVoids);

                                if (outcome == ProcessFileOutcome.Synced)
                                {
                                    syncedCount++;
                                    batchCounter++;
                                    if (syncedCount % NotificationMilestone == 0)
                                    {
                                        trans.Commit();
                                        trans.Dispose();
                                        trans = conn.BeginTransaction();
                                        batchCounter = 0;

                                        UpdateStatus($"Historical Import: {syncedCount} synced...");
                                        NotifyBalloon(
                                            "Robinsons Mall Linking - Cloud Sync",
                                            $"Historical import: {syncedCount} transaction(s) synced...",
                                            ToolTipIcon.Info);
                                    }
                                }
                                else if (outcome == ProcessFileOutcome.RegisteredExisting)
                                {
                                    registeredOnlyCount++;
                                    batchCounter++;
                                }
                                else
                                {
                                    batchCounter++;
                                }
                            }

                            if (batchCounter >= BatchCommitSize)
                            {
                                trans.Commit();
                                trans.Dispose();
                                trans = conn.BeginTransaction();
                                batchCounter = 0;
                            }
                        }

                        trans.Commit();
                    }
                    catch
                    {
                        try { trans.Rollback(); } catch { }
                        throw;
                    }
                    finally
                    {
                        trans.Dispose();
                    }

                    RefreshTotalTrackedCount(conn);
                    _historicalImportDone = true;

                    LogInfo($"[Historical Import] Completed. Ingested: {syncedCount}, Registered existing: {registeredOnlyCount}.");
                    if (syncedCount > 0)
                    {
                        NotifyBalloon(
                            "Robinsons Mall Linking - Cloud Sync",
                            $"Historical import complete: {syncedCount} transaction(s) synced, {registeredOnlyCount} existing registered.",
                            ToolTipIcon.Info);
                    }
                    UpdateStatus($"{ActiveModeLabel}: {_totalTrackedCount} tracked");
                    return syncedCount;
                }
            }
            catch (Exception ex)
            {
                LogError($"[Historical Import] Error: {ex.Message}", ex);
                return 0;
            }
            finally
            {
                _syncLock.Release();
            }
        }

        /// <summary>
        /// Synchronizes all pending XML files from the active source (Cloud XML primary, or XMLOut fallback).
        /// Thread-safe, serialized via SemaphoreSlim; if a sync is already running, waits for it to finish
        /// when waitForRunningSync is true (used as a Pre-EOD Sync Barrier).
        /// </summary>
        public int SyncNow(bool userInitiated = false, bool waitForRunningSync = false)
        {
            if (waitForRunningSync)
            {
                _syncLock.Wait();
            }
            else
            {
                if (!_syncLock.Wait(0))
                {
                    if (userInitiated)
                    {
                        NotifyBalloon(
                            "Robinsons Mall Linking - Cloud Sync",
                            "A sync is already in progress.",
                            ToolTipIcon.Info);
                    }
                    return 0;
                }
            }

            try
            {
                if (string.IsNullOrWhiteSpace(_databaseFilePath)) return 0;

                if (!ResolveActiveSource(out string folder, out bool isCloudMode))
                {
                    if (userInitiated)
                    {
                        NotifyBalloon(
                            "Robinsons Mall Linking - Cloud Sync",
                            $"XML folder not found: '{folder}'",
                            ToolTipIcon.Warning);
                    }
                    return 0;
                }

                _activeWatchPath = folder;
                _isCloudMode = isCloudMode;
                string modeLabel = ActiveModeLabel;

                using (var conn = OpenConnection())
                {
                    EnsureSchemaAndPragmas(conn);
                    var state = LoadTrackingState(conn);

                    var rawFiles = SafeEnumerateXmlFiles(folder, recursive: isCloudMode);
                    var pending = rawFiles
                        .Where(f => !IsAlreadyTracked(f, folder, state))
                        .OrderBy(f => GetFileSortTimestamp(f))
                        .ThenBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (pending.Count == 0)
                    {
                        _lastSyncTime = DateTime.Now;
                        RefreshTotalTrackedCount(conn);
                        UpdateStatus($"{modeLabel}: Up to date ({_totalTrackedCount} | {_lastSyncTime.Value:hh:mm tt})");

                        if (userInitiated)
                        {
                            NotifyBalloon(
                                $"Robinsons Mall Linking - {modeLabel}",
                                $"Already up to date ({_totalTrackedCount} file(s) tracked).",
                                ToolTipIcon.Info);
                        }
                        return 0;
                    }

                    LogInfo($"[{modeLabel}] Starting sync of {pending.Count} new XML file(s) from '{folder}'...");
                    UpdateStatus($"{modeLabel}: Syncing {pending.Count} file(s)...");

                    int syncedTransactions = 0;
                    int batchCounter = 0;
                    var committedFallbackFiles = new List<string>();

                    SQLiteTransaction trans = conn.BeginTransaction();
                    try
                    {
                        foreach (string filePath in pending)
                        {
                            string fileName = Path.GetFileName(filePath);
                            if (string.IsNullOrEmpty(fileName)) continue;

                            string fileKey = GetTrackingKey(filePath, folder);
                            string fileTs = GetFileSortTimestamp(filePath);

                            if (IsIgnoredNonSalesFile(fileName))
                            {
                                RecordProcessedFile(conn, trans, fileKey, fileName, "IGNORED", "SUCCESS", "", "", fileTs, 0);
                                state.ProcessedKeys.Add(fileKey);
                                if (IsGloballyUniqueFileName(fileName)) state.ProcessedUniqueNames.Add(fileName);
                                if (!isCloudMode) committedFallbackFiles.Add(filePath);
                                batchCounter++;
                            }
                            else
                            {
                                string content = ReadXmlWithRetry(filePath, out bool isLocked);
                                if (isLocked || string.IsNullOrWhiteSpace(content))
                                {
                                    // File is still being downloaded/written by cloud sync client; retry on next debounce/sweep
                                    continue;
                                }

                                ProcessFileOutcome outcome = ProcessSingleXml(
                                    conn, trans, filePath, fileKey, fileName, fileTs, content, state);

                                if (outcome == ProcessFileOutcome.Synced)
                                {
                                    syncedTransactions++;
                                    batchCounter++;
                                    if (!isCloudMode) committedFallbackFiles.Add(filePath);

                                    if (syncedTransactions % NotificationMilestone == 0)
                                    {
                                        trans.Commit();
                                        trans.Dispose();

                                        if (!isCloudMode && committedFallbackFiles.Count > 0)
                                        {
                                            MoveFallbackFilesToProcessed(folder, committedFallbackFiles);
                                            committedFallbackFiles.Clear();
                                        }

                                        trans = conn.BeginTransaction();
                                        batchCounter = 0;

                                        UpdateStatus($"{modeLabel}: Syncing... ({syncedTransactions} synced)");
                                        NotifyBalloon(
                                            $"Robinsons Mall Linking - {modeLabel}",
                                            $"Synced {syncedTransactions} transaction(s) to database...",
                                            ToolTipIcon.Info);
                                    }
                                }
                                else if (outcome == ProcessFileOutcome.IgnoredOrStale)
                                {
                                    if (!isCloudMode) committedFallbackFiles.Add(filePath);
                                    batchCounter++;
                                }
                                else
                                {
                                    batchCounter++;
                                }
                            }

                            if (batchCounter >= BatchCommitSize)
                            {
                                trans.Commit();
                                trans.Dispose();

                                if (!isCloudMode && committedFallbackFiles.Count > 0)
                                {
                                    MoveFallbackFilesToProcessed(folder, committedFallbackFiles);
                                    committedFallbackFiles.Clear();
                                }

                                trans = conn.BeginTransaction();
                                batchCounter = 0;
                            }
                        }

                        trans.Commit();

                        if (!isCloudMode && committedFallbackFiles.Count > 0)
                        {
                            MoveFallbackFilesToProcessed(folder, committedFallbackFiles);
                            committedFallbackFiles.Clear();
                        }
                    }
                    catch
                    {
                        try { trans.Rollback(); } catch { }
                        throw;
                    }
                    finally
                    {
                        trans.Dispose();
                    }

                    _lastSyncTime = DateTime.Now;
                    RefreshTotalTrackedCount(conn);

                    LogInfo($"[{modeLabel}] Sync finished. Synced {syncedTransactions} new transaction(s) out of {pending.Count} file(s).");
                    UpdateStatus($"{modeLabel}: Up to date ({_totalTrackedCount} | {_lastSyncTime.Value:hh:mm tt})");

                    if (syncedTransactions > 0 || userInitiated)
                    {
                        string msg = syncedTransactions > 0
                            ? $"Sync complete: {syncedTransactions} new transaction(s) synced."
                            : $"Sync complete: All files are already up to date ({_totalTrackedCount} tracked).";
                        NotifyBalloon($"Robinsons Mall Linking - {modeLabel}", msg, ToolTipIcon.Info);
                    }

                    return syncedTransactions;
                }
            }
            catch (Exception ex)
            {
                LogError($"SyncNow error: {ex.Message}", ex);
                UpdateStatus($"{ActiveModeLabel}: Sync Error (see log)");
                if (userInitiated)
                {
                    NotifyBalloon(
                        "Robinsons Mall Linking - Cloud Sync",
                        $"Sync error: {ex.Message}",
                        ToolTipIcon.Error);
                }
                return 0;
            }
            finally
            {
                _syncLock.Release();
            }
        }

        private enum ProcessFileOutcome
        {
            Synced,
            RegisteredExisting,
            IgnoredOrStale,
            Failed
        }

        private ProcessFileOutcome ProcessHistoricalSingleXml(
            SQLiteConnection conn,
            SQLiteTransaction trans,
            string filePath,
            string fileKey,
            string fileName,
            string fileTs,
            string content,
            TrackingState state,
            HashSet<string> preExistingOrders,
            HashSet<string> preExistingVoids)
        {
            try
            {
                XDocument doc = XDocument.Parse(content);
                XElement orderElement = doc.Element("Order") ?? doc.Descendants("Order").FirstOrDefault();
                XElement voidOrderElement = FindVoidOrderElement(doc);

                if (orderElement != null)
                {
                    string rawOrderNo = orderElement.Attribute("orderNo")?.Value?.Trim();
                    string accDate = ResolveAccDate(orderElement, filePath);
                    string scopedOrderKey = BuildScopedOrderKey(accDate, rawOrderNo);
                    string cloudId = orderElement.Attribute("CloudID")?.Value?.Trim() ?? string.Empty;

                    if (!string.IsNullOrWhiteSpace(rawOrderNo) && preExistingOrders.Contains(scopedOrderKey))
                    {
                        // Pre-existing order already in RobinsonTemp.db for this date: register tracking only, zero overwrite/duplication
                        RecordProcessedFile(conn, trans, fileKey, fileName, "HISTORICAL", "SUCCESS", accDate, scopedOrderKey, fileTs, 0, cloudId);
                        MarkTrackedInMemory(state, fileKey, fileName, scopedOrderKey, fileTs, cloudId, accDate);
                        return ProcessFileOutcome.RegisteredExisting;
                    }
                }
                else if (voidOrderElement != null)
                {
                    string rawOrderId = voidOrderElement.Attribute("orderid")?.Value?.Trim();
                    string cloudId = voidOrderElement.Attribute("CloudID")?.Value?.Trim() ?? string.Empty;
                    string voidAccDate = ResolveVoidAccDate(doc, filePath, fileTs, cloudId, state);
                    string scopedVoidId = BuildScopedOrderKey(voidAccDate, rawOrderId);

                    if (!string.IsNullOrWhiteSpace(rawOrderId) &&
                        (preExistingVoids.Contains(scopedVoidId) || (!string.IsNullOrEmpty(cloudId) && preExistingVoids.Contains("CID:" + cloudId))))
                    {
                        RecordProcessedFile(conn, trans, fileKey, fileName, "HISTORICAL", "SUCCESS", voidAccDate, scopedVoidId, fileTs, 0, cloudId);
                        MarkTrackedInMemory(state, fileKey, fileName, null, fileTs);
                        return ProcessFileOutcome.RegisteredExisting;
                    }
                }

                // Missing from DB -> ingest cleanly via the standard parser
                return ProcessParsedDocument(conn, trans, doc, filePath, fileKey, fileName, fileTs, state);
            }
            catch (Exception ex)
            {
                return HandleCorruptXml(conn, trans, filePath, fileKey, fileName, fileTs, state, ex);
            }
        }

        private ProcessFileOutcome ProcessSingleXml(
            SQLiteConnection conn,
            SQLiteTransaction trans,
            string filePath,
            string fileKey,
            string fileName,
            string fileTs,
            string content,
            TrackingState state)
        {
            try
            {
                XDocument doc = XDocument.Parse(content);
                return ProcessParsedDocument(conn, trans, doc, filePath, fileKey, fileName, fileTs, state);
            }
            catch (Exception ex)
            {
                return HandleCorruptXml(conn, trans, filePath, fileKey, fileName, fileTs, state, ex);
            }
        }

        /// <summary>
        /// Parses & upserts an XML document using the EXACT Robinsons XML-to-SQLite mapping
        /// (preserving first Discount/Tax element semantics, raw discount sign convention,
        /// native OrderNo/OrderID leading-zero format, and STARTTIME cutoff logic).
        /// </summary>
        private ProcessFileOutcome ProcessParsedDocument(
            SQLiteConnection conn,
            SQLiteTransaction trans,
            XDocument doc,
            string filePath,
            string fileKey,
            string fileName,
            string fileTs,
            TrackingState state)
        {
            XElement orderElement = doc.Element("Order") ?? doc.Descendants("Order").FirstOrDefault();
            XElement voidOrderElement = FindVoidOrderElement(doc);

            if (orderElement == null && voidOrderElement == null)
            {
                RecordProcessedFile(conn, trans, fileKey, fileName, "IGNORED", "SUCCESS", "", "", fileTs, 0);
                MarkTrackedInMemory(state, fileKey, fileName, null, fileTs);
                return ProcessFileOutcome.IgnoredOrStale;
            }

            if (orderElement != null)
            {
                string version = orderElement.Attribute("version")?.Value ?? string.Empty;
                string storeName = orderElement.Attribute("storename")?.Value ?? string.Empty;
                string rawOrderNo = orderElement.Attribute("orderNo")?.Value?.Trim() ?? string.Empty;
                string cloudId = orderElement.Attribute("CloudID")?.Value?.Trim() ?? string.Empty;
                decimal subtotal = ParseDecimal(orderElement.Attribute("subtotal")?.Value);
                decimal tips = ParseDecimal(orderElement.Attribute("tips")?.Value);
                decimal serviceCharge = ParseDecimal(orderElement.Attribute("serviceCharge")?.Value);
                decimal total = ParseDecimal(orderElement.Attribute("total")?.Value);
                int voided = ParseInt(orderElement.Attribute("void")?.Value);
                string accDate = ResolveAccDate(orderElement, filePath);
                int salesType = ParseInt(orderElement.Attribute("salestype")?.Value);

                // Scope OrderNo by business date (yyyyMMdd_OrderNo) so daily POS counter resets
                // (e.g. 000000000001 on 2026-11-05, 2026-11-10, 2026-11-11) NEVER overwrite prior days
                // or cause cross-day void collisions.
                string orderNo = BuildScopedOrderKey(accDate, rawOrderNo);

                var itemsElement = orderElement.Element("Items");
                var itemNodes = itemsElement != null ? itemsElement.Elements("Item").ToList() : new List<XElement>();
                var paymentsElement = orderElement.Element("Payments");
                var paymentNodes = paymentsElement != null ? paymentsElement.Elements("Payment").ToList() : new List<XElement>();
                var discountsElement = orderElement.Element("Discounts");
                var discountElement = discountsElement?.Element("Discount");
                var taxesElement = orderElement.Element("Taxes");
                var taxElement = taxesElement?.Element("Tax");

                // Skip empty table draft placeholders (0 total, 0 void, 0 items, 0 payments, no discount)
                bool isEmptyDraft = (total == 0M && voided == 0 && itemNodes.Count == 0 && paymentNodes.Count == 0 && discountElement == null);
                if (isEmptyDraft)
                {
                    RecordProcessedFile(conn, trans, fileKey, fileName, "IGNORED", "SUCCESS", accDate, orderNo, fileTs, 0, cloudId);
                    MarkTrackedInMemory(state, fileKey, fileName, null, fileTs);
                    return ProcessFileOutcome.IgnoredOrStale;
                }

                // Chronological Timestamp Guard: prevent an older out-of-order XML from overwriting a newer finalized order
                if (!string.IsNullOrWhiteSpace(orderNo) &&
                    state.OrderLatestTimestamps.TryGetValue(orderNo, out string latestTs) &&
                    !string.IsNullOrEmpty(latestTs) &&
                    string.CompareOrdinal(fileTs, latestTs) < 0)
                {
                    LogInfo($"Skipping stale XML '{fileName}' ({fileTs}) for OrderNo '{orderNo}'; newer version ({latestTs}) is already stored.");
                    RecordProcessedFile(conn, trans, fileKey, fileName, "ORDER", "SUCCESS", accDate, orderNo, fileTs, 0, cloudId);
                    MarkTrackedInMemory(state, fileKey, fileName, null, fileTs, cloudId, accDate);
                    return ProcessFileOutcome.IgnoredOrStale;
                }

                // Paid-order guard: do not let an unpaid XML (0 payments, void=0) wipe out an already paid order
                if (!string.IsNullOrWhiteSpace(orderNo) && paymentNodes.Count == 0 && voided == 0)
                {
                    if (OrderHasPayments(conn, trans, orderNo))
                    {
                        LogInfo($"Skipping unpaid draft XML '{fileName}' for already paid OrderNo '{orderNo}'.");
                        RecordProcessedFile(conn, trans, fileKey, fileName, "ORDER", "SUCCESS", accDate, orderNo, fileTs, 0, cloudId);
                        MarkTrackedInMemory(state, fileKey, fileName, null, fileTs, cloudId, accDate);
                        return ProcessFileOutcome.IgnoredOrStale;
                    }
                }

                // Atomic delete + insert inside the active SQLiteTransaction (zero duplication!)
                if (!string.IsNullOrWhiteSpace(orderNo))
                {
                    DeleteByColumn(conn, trans, "orderdata", "OrderNo", orderNo);
                    DeleteByColumn(conn, trans, "discountdata", "OrderNo", orderNo);
                    DeleteByColumn(conn, trans, "taxdata", "OrderNo", orderNo);
                    DeleteByColumn(conn, trans, "itemdata", "OrderNo", orderNo);
                    DeleteByColumn(conn, trans, "paymentdata", "OrderNo", orderNo);
                }

                // Insert into orderdata
                using (var cmd = new SQLiteCommand(@"
                    INSERT INTO orderdata (Version, StoreName, OrderNo, Subtotal, Tips, ServiceCharge, Total, Void, AccDate, SalesType)
                    VALUES (@Version, @StoreName, @OrderNo, @Subtotal, @Tips, @ServiceCharge, @Total, @Void, @AccDate, @SalesType);", conn, trans))
                {
                    cmd.Parameters.AddWithValue("@Version", version);
                    cmd.Parameters.AddWithValue("@StoreName", storeName);
                    cmd.Parameters.AddWithValue("@OrderNo", orderNo);
                    cmd.Parameters.AddWithValue("@Subtotal", subtotal);
                    cmd.Parameters.AddWithValue("@Tips", tips);
                    cmd.Parameters.AddWithValue("@ServiceCharge", serviceCharge);
                    cmd.Parameters.AddWithValue("@Total", total);
                    cmd.Parameters.AddWithValue("@Void", voided);
                    cmd.Parameters.AddWithValue("@AccDate", accDate ?? string.Empty);
                    cmd.Parameters.AddWithValue("@SalesType", salesType);
                    cmd.ExecuteNonQuery();
                }

                // Handle Discount (exact parity with existing XMLOut parser: first <Discount> element & exact raw sign/value)
                if (discountElement != null)
                {
                    string disctype = discountElement.Attribute("type")?.Value ?? string.Empty;
                    decimal discvalue = ParseDecimal(discountElement.Attribute("value")?.Value);

                    using (var cmd = new SQLiteCommand(@"
                        INSERT INTO discountdata (OrderNo, Type, Amount)
                        VALUES (@OrderNo, @Type, @Amount);", conn, trans))
                    {
                        cmd.Parameters.AddWithValue("@OrderNo", orderNo);
                        cmd.Parameters.AddWithValue("@Type", disctype);
                        cmd.Parameters.AddWithValue("@Amount", discvalue);
                        cmd.ExecuteNonQuery();
                    }
                }

                // Handle Tax (exact parity with existing XMLOut parser: first <Tax> element & exact raw value)
                if (taxElement != null)
                {
                    string taxtype = taxElement.Attribute("type")?.Value ?? string.Empty;
                    string taxname = taxElement.Attribute("name")?.Value ?? string.Empty;
                    decimal taxamount = ParseDecimal(taxElement.Attribute("amount")?.Value);

                    using (var cmd = new SQLiteCommand(@"
                        INSERT INTO taxdata (OrderNo, Type, Name, Value)
                        VALUES (@OrderNo, @Type, @Name, @Value);", conn, trans))
                    {
                        cmd.Parameters.AddWithValue("@OrderNo", orderNo);
                        cmd.Parameters.AddWithValue("@Type", taxtype);
                        cmd.Parameters.AddWithValue("@Name", taxname);
                        cmd.Parameters.AddWithValue("@Value", taxamount);
                        cmd.ExecuteNonQuery();
                    }
                }

                // Handle Items
                foreach (var itemElement in itemNodes)
                {
                    int seqNo = ParseInt(itemElement.Attribute("SeqNo")?.Value);
                    string menuKey = itemElement.Attribute("MenuKey")?.Value ?? string.Empty;
                    string menuNo = itemElement.Attribute("MenuNo")?.Value ?? string.Empty;
                    string menuName = itemElement.Attribute("MenuName")?.Value ?? string.Empty;
                    int qty = ParseInt(itemElement.Attribute("Qty")?.Value);
                    decimal priceBefDisc = ParseDecimal(itemElement.Attribute("PriceBefDisc")?.Value);
                    decimal priceAftDisc = ParseDecimal(itemElement.Attribute("PriceAftDisc")?.Value);
                    string taxCode = itemElement.Attribute("TaxCode")?.Value ?? string.Empty;
                    decimal totalTax = ParseDecimal(itemElement.Attribute("TotalTax")?.Value);
                    decimal price = ParseDecimal(itemElement.Attribute("Price")?.Value);

                    using (var cmd = new SQLiteCommand(@"
                        INSERT INTO itemdata (SeqNo, OrderNo, MenuKey, MenuNo, MenuName, Qty, PriceBefDisc, PriceAftDisc, TaxCode, TotalTax, Price)
                        VALUES (@SeqNo, @OrderNo, @MenuKey, @MenuNo, @MenuName, @Qty, @PriceBefDisc, @PriceAftDisc, @TaxCode, @TotalTax, @Price);", conn, trans))
                    {
                        cmd.Parameters.AddWithValue("@SeqNo", seqNo);
                        cmd.Parameters.AddWithValue("@OrderNo", orderNo);
                        cmd.Parameters.AddWithValue("@MenuKey", menuKey);
                        cmd.Parameters.AddWithValue("@MenuNo", menuNo);
                        cmd.Parameters.AddWithValue("@MenuName", menuName);
                        cmd.Parameters.AddWithValue("@Qty", qty);
                        cmd.Parameters.AddWithValue("@PriceBefDisc", priceBefDisc);
                        cmd.Parameters.AddWithValue("@PriceAftDisc", priceAftDisc);
                        cmd.Parameters.AddWithValue("@TaxCode", taxCode);
                        cmd.Parameters.AddWithValue("@TotalTax", totalTax);
                        cmd.Parameters.AddWithValue("@Price", price);
                        cmd.ExecuteNonQuery();
                    }
                }

                // Handle Payments
                foreach (var paymentElement in paymentNodes)
                {
                    string type = paymentElement.Attribute("type")?.Value ?? string.Empty;
                    string name = paymentElement.Attribute("name")?.Value ?? string.Empty;
                    decimal amount = ParseDecimal(paymentElement.Attribute("amount")?.Value);

                    using (var cmd = new SQLiteCommand(@"
                        INSERT INTO paymentdata (OrderNo, Type, Name, Amount)
                        VALUES (@OrderNo, @Type, @Name, @Amount);", conn, trans))
                    {
                        cmd.Parameters.AddWithValue("@OrderNo", orderNo);
                        cmd.Parameters.AddWithValue("@Type", type);
                        cmd.Parameters.AddWithValue("@Name", name);
                        cmd.Parameters.AddWithValue("@Amount", amount);
                        cmd.ExecuteNonQuery();
                    }
                }

                // If a VoidOrder with this exact CloudID arrived out-of-order earlier, align its OrderID with this order's scoped key
                if (!string.IsNullOrEmpty(cloudId) && !string.IsNullOrWhiteSpace(orderNo))
                {
                    using (var reconcileCmd = new SQLiteCommand(
                        "UPDATE voiddata SET OrderID = @OrderNo WHERE CloudID = @CloudID AND OrderID <> @OrderNo;", conn, trans))
                    {
                        reconcileCmd.Parameters.AddWithValue("@OrderNo", orderNo);
                        reconcileCmd.Parameters.AddWithValue("@CloudID", cloudId);
                        reconcileCmd.ExecuteNonQuery();
                    }
                }

                RecordProcessedFile(conn, trans, fileKey, fileName, "ORDER", "SUCCESS", accDate, orderNo, fileTs, 0, cloudId);
                MarkTrackedInMemory(state, fileKey, fileName, orderNo, fileTs, cloudId, accDate);
            }

            // Handle VoidOrder (can appear standalone or in Request wrapper)
            if (voidOrderElement != null)
            {
                string empId = voidOrderElement.Attribute("empid")?.Value ?? string.Empty;
                string rawOrderId = voidOrderElement.Attribute("orderid")?.Value?.Trim() ?? string.Empty;
                string cloudId = voidOrderElement.Attribute("CloudID")?.Value?.Trim() ?? string.Empty;
                string reason = voidOrderElement.Attribute("reason")?.Value ?? string.Empty;
                string empName = voidOrderElement.Attribute("empname")?.Value ?? string.Empty;

                string voidAccDate = ResolveVoidAccDate(doc, filePath, fileTs, cloudId, state);
                string scopedOrderId = BuildScopedOrderKey(voidAccDate, rawOrderId);

                if (!string.IsNullOrWhiteSpace(scopedOrderId))
                {
                    DeleteByColumn(conn, trans, "voiddata", "OrderID", scopedOrderId);
                }
                if (!string.IsNullOrEmpty(cloudId))
                {
                    DeleteByColumn(conn, trans, "voiddata", "CloudID", cloudId);
                }

                using (var cmd = new SQLiteCommand(@"
                    INSERT INTO voiddata (EmpID, OrderID, CloudID, Reason, EmpName)
                    VALUES (@EmpID, @OrderID, @CloudID, @Reason, @EmpName);", conn, trans))
                {
                    cmd.Parameters.AddWithValue("@EmpID", empId);
                    cmd.Parameters.AddWithValue("@OrderID", scopedOrderId);
                    cmd.Parameters.AddWithValue("@CloudID", cloudId);
                    cmd.Parameters.AddWithValue("@Reason", reason);
                    cmd.Parameters.AddWithValue("@EmpName", empName);
                    cmd.ExecuteNonQuery();
                }

                if (orderElement == null)
                {
                    RecordProcessedFile(conn, trans, fileKey, fileName, "VOID", "SUCCESS", voidAccDate, scopedOrderId, fileTs, 0, cloudId);
                    MarkTrackedInMemory(state, fileKey, fileName, null, fileTs);
                }
            }

            return ProcessFileOutcome.Synced;
        }

        private ProcessFileOutcome HandleCorruptXml(
            SQLiteConnection conn,
            SQLiteTransaction trans,
            string filePath,
            string fileKey,
            string fileName,
            string fileTs,
            TrackingState state,
            Exception ex)
        {
            int retryCount = state.RetryCounts.TryGetValue(fileKey, out int current) ? current + 1 : 1;
            state.RetryCounts[fileKey] = retryCount;

            string status = retryCount >= MaxCorruptRetries ? "FAILED" : "RETRY";
            RecordProcessedFile(conn, trans, fileKey, fileName, "ERROR", status, "", "", fileTs, retryCount);

            if (retryCount >= MaxCorruptRetries)
            {
                state.ProcessedKeys.Add(fileKey);
                LogError($"Poison-pill XML isolated after {retryCount} retries ('{filePath}'): {ex.Message}");
            }
            else
            {
                LogInfo($"XML parse retry {retryCount}/{MaxCorruptRetries} for '{fileName}': {ex.Message}");
            }

            return ProcessFileOutcome.Failed;
        }

        private static XElement FindVoidOrderElement(XDocument doc)
        {
            XElement requestElement = doc.Element("Request");
            if (requestElement != null)
            {
                XElement nested = requestElement.Element("Request");
                if (nested != null)
                {
                    var v = nested.Element("VoidOrder");
                    if (v != null) return v;
                }

                var direct = requestElement.Element("VoidOrder");
                if (direct != null) return direct;
            }

            return doc.Descendants("VoidOrder").FirstOrDefault();
        }

        /// <summary>
        /// Resolves AccDate using the exact STARTTIME cutoff logic from frmMallLinking.cs,
        /// with a dated-subfolder fallback only when the accDate attribute is empty/missing.
        /// </summary>
        private static string ResolveAccDate(XElement orderElement, string xmlFilePath)
        {
            string accDate = orderElement.Attribute("accDate")?.Value?.Trim();

            // Normalize dashed dates like 2026-11-10 to 20261110 if present in Cloud XML
            if (!string.IsNullOrWhiteSpace(accDate) && accDate.Contains("-"))
            {
                accDate = accDate.Replace("-", "");
            }

            if (string.IsNullOrWhiteSpace(accDate))
            {
                accDate = ExtractDateFromPath(xmlFilePath);
            }

            TimeSpan cutoffStart = new TimeSpan(4, 0, 0);
            if (TimeSpan.TryParse(GlobalVar.STARTTIME, out TimeSpan parsedCutoff) && parsedCutoff != TimeSpan.Zero)
            {
                cutoffStart = parsedCutoff;
            }

            DateTime txTimestamp = DateTime.Now;
            if (!string.IsNullOrEmpty(xmlFilePath))
            {
                string fileBaseName = Path.GetFileName(xmlFilePath);
                if (fileBaseName.Length >= 14 &&
                    DateTime.TryParseExact(fileBaseName.Substring(0, 14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsedFileDt))
                {
                    txTimestamp = parsedFileDt;
                }
                else if (File.Exists(xmlFilePath))
                {
                    txTimestamp = File.GetLastWriteTime(xmlFilePath);
                }
            }

            if (txTimestamp.TimeOfDay < cutoffStart && !string.IsNullOrWhiteSpace(accDate))
            {
                string txCalendarDate = txTimestamp.Date.ToString("yyyyMMdd");
                if (string.Equals(accDate, txCalendarDate, StringComparison.OrdinalIgnoreCase))
                {
                    accDate = txTimestamp.Date.AddDays(-1).ToString("yyyyMMdd");
                }
            }

            return accDate ?? string.Empty;
        }

        private void EnsureDatabaseReady()
        {
            if (string.IsNullOrWhiteSpace(_databaseFilePath)) return;

            try
            {
                using (var conn = OpenConnection())
                {
                    EnsureSchemaAndPragmas(conn);
                    RefreshTotalTrackedCount(conn);
                }
            }
            catch (Exception ex)
            {
                LogError($"EnsureDatabaseReady error: {ex.Message}", ex);
            }
        }

        private SQLiteConnection OpenConnection()
        {
            string dir = Path.GetDirectoryName(_databaseFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }

            string connString = $"Data Source={_databaseFilePath};Version=3;Busy Timeout=5000;";
            var conn = new SQLiteConnection(connString);
            conn.Open();
            return conn;
        }

        private static string BuildScopedOrderKey(string accDate, string rawOrderNo)
        {
            if (string.IsNullOrWhiteSpace(rawOrderNo)) return string.Empty;
            if (!string.IsNullOrWhiteSpace(accDate) && !rawOrderNo.StartsWith(accDate + "_", StringComparison.OrdinalIgnoreCase))
            {
                return accDate.Trim() + "_" + rawOrderNo.Trim();
            }
            return rawOrderNo.Trim();
        }

        /// <summary>
        /// Resolves the true business date (AccDate) for a VoidOrder XML:
        /// 1) Exact CloudID lookup against already-synced POSTORDERs,
        /// 2) Request time="..." attribute (with STARTTIME cross-midnight cutoff),
        /// 3) 14-digit filename timestamp prefix (with STARTTIME cutoff),
        /// 4) Folder date fallback only as last resort (since cloud backup folders can hold prior days' voids).
        /// </summary>
        private static string ResolveVoidAccDate(
            XDocument doc,
            string filePath,
            string fileTs,
            string cloudId,
            TrackingState state)
        {
            // 1. Exact CloudID match against synced orders
            if (!string.IsNullOrEmpty(cloudId) &&
                state.CloudIdToAccDate.TryGetValue(cloudId, out string matchedAccDate) &&
                !string.IsNullOrEmpty(matchedAccDate))
            {
                return matchedAccDate;
            }

            TimeSpan cutoffStart = new TimeSpan(4, 0, 0);
            if (TimeSpan.TryParse(GlobalVar.STARTTIME, out TimeSpan parsedCutoff) && parsedCutoff != TimeSpan.Zero)
            {
                cutoffStart = parsedCutoff;
            }

            // 2. <Request time="yyyy-MM-dd HH:mm:ss">
            string reqTime = doc.Element("Request")?.Attribute("time")?.Value?.Trim();
            if (!string.IsNullOrWhiteSpace(reqTime) &&
                DateTime.TryParse(reqTime, CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsedReqDt))
            {
                DateTime bizDate = parsedReqDt.TimeOfDay < cutoffStart ? parsedReqDt.Date.AddDays(-1) : parsedReqDt.Date;
                return bizDate.ToString("yyyyMMdd");
            }

            // 3. 14-digit filename timestamp prefix
            if (!string.IsNullOrEmpty(fileTs) && fileTs.Length >= 14 &&
                DateTime.TryParseExact(fileTs.Substring(0, 14), "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime parsedFileDt))
            {
                DateTime bizDate = parsedFileDt.TimeOfDay < cutoffStart ? parsedFileDt.Date.AddDays(-1) : parsedFileDt.Date;
                return bizDate.ToString("yyyyMMdd");
            }

            // 4. Last resort: folder date
            return ExtractDateFromPath(filePath);
        }

        private static void EnsureSchemaAndPragmas(SQLiteConnection conn)
        {
            using (var cmd = new SQLiteCommand(@"
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 5000;

                CREATE TABLE IF NOT EXISTS sync_metadata (
                    Key TEXT PRIMARY KEY,
                    Value TEXT
                );

                CREATE TABLE IF NOT EXISTS processed_files (
                    FileKey TEXT PRIMARY KEY,
                    FileName TEXT NOT NULL,
                    FileType TEXT NOT NULL,
                    Status TEXT NOT NULL,
                    AccDate TEXT,
                    OrderNo TEXT,
                    FileTimestamp TEXT,
                    RetryCount INTEGER DEFAULT 0,
                    ProcessedAt TEXT NOT NULL,
                    CloudID TEXT
                );

                CREATE INDEX IF NOT EXISTS idx_processed_files_filename ON processed_files(FileName);
                CREATE INDEX IF NOT EXISTS idx_processed_files_orderno ON processed_files(OrderNo);
                CREATE INDEX IF NOT EXISTS idx_processed_files_accdate ON processed_files(AccDate);

                CREATE INDEX IF NOT EXISTS idx_orderdata_orderno ON orderdata(OrderNo);
                CREATE INDEX IF NOT EXISTS idx_orderdata_accdate ON orderdata(AccDate);
                CREATE INDEX IF NOT EXISTS idx_itemdata_orderno ON itemdata(OrderNo);
                CREATE INDEX IF NOT EXISTS idx_paymentdata_orderno ON paymentdata(OrderNo);
                CREATE INDEX IF NOT EXISTS idx_discountdata_orderno ON discountdata(OrderNo);
                CREATE INDEX IF NOT EXISTS idx_taxdata_orderno ON taxdata(OrderNo);
                CREATE INDEX IF NOT EXISTS idx_voiddata_orderid ON voiddata(OrderID);
            ", conn))
            {
                cmd.ExecuteNonQuery();
            }

            // Safely add CloudID column if upgrading an existing v1 processed_files table
            bool hasCloudIdCol = false;
            using (var pragmaCmd = new SQLiteCommand("PRAGMA table_info(processed_files);", conn))
            using (var reader = pragmaCmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (string.Equals(reader.GetString(1), "CloudID", StringComparison.OrdinalIgnoreCase))
                    {
                        hasCloudIdCol = true;
                        break;
                    }
                }
            }
            if (!hasCloudIdCol)
            {
                using (var alterCmd = new SQLiteCommand("ALTER TABLE processed_files ADD COLUMN CloudID TEXT;", conn))
                {
                    alterCmd.ExecuteNonQuery();
                }
            }

            using (var idxCmd = new SQLiteCommand(
                "CREATE INDEX IF NOT EXISTS idx_processed_files_cloudid ON processed_files(CloudID);", conn))
            {
                idxCmd.ExecuteNonQuery();
            }

            // One-time automatic self-heal from v1 (un-scoped OrderNo) to v2 (date-scoped yyyyMMdd_OrderNo + CloudID void matching):
            // Only triggers on DBs that already have v1 processed_files rows (never wipes pre-Cloud-XML legacy DBs where processed_files is empty),
            // and NEVER touches eodslsdata or batchfile.
            int schemaVersion = 0;
            using (var verCmd = new SQLiteCommand("SELECT Value FROM sync_metadata WHERE Key = 'SyncSchemaVersion';", conn))
            {
                object v = verCmd.ExecuteScalar();
                if (v != null && v != DBNull.Value) int.TryParse(v.ToString(), out schemaVersion);
            }

            if (schemaVersion < 2)
            {
                long processedRows = 0;
                using (var c2 = new SQLiteCommand("SELECT COUNT(*) FROM processed_files;", conn))
                    processedRows = Convert.ToInt64(c2.ExecuteScalar());

                if (processedRows > 0)
                {
                    using (var tx = conn.BeginTransaction())
                    using (var resetCmd = new SQLiteCommand(@"
                        DELETE FROM orderdata;
                        DELETE FROM discountdata;
                        DELETE FROM taxdata;
                        DELETE FROM itemdata;
                        DELETE FROM paymentdata;
                        DELETE FROM voiddata;
                        DELETE FROM processed_files;
                        INSERT OR REPLACE INTO sync_metadata (Key, Value) VALUES ('SyncSchemaVersion', '2');
                    ", conn, tx))
                    {
                        resetCmd.ExecuteNonQuery();
                        tx.Commit();
                    }
                }
                else
                {
                    using (var setVer = new SQLiteCommand(
                        "INSERT OR REPLACE INTO sync_metadata (Key, Value) VALUES ('SyncSchemaVersion', '2');", conn))
                    {
                        setVer.ExecuteNonQuery();
                    }
                }
            }
        }

        private class TrackingState
        {
            public HashSet<string> ProcessedKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> ProcessedUniqueNames { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> OrderLatestTimestamps { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, string> CloudIdToAccDate { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, int> RetryCounts { get; } = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        private static TrackingState LoadTrackingState(SQLiteConnection conn)
        {
            var state = new TrackingState();
            using (var cmd = new SQLiteCommand(
                "SELECT FileKey, FileName, FileType, Status, AccDate, OrderNo, FileTimestamp, RetryCount, CloudID FROM processed_files", conn))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    string fileKey = reader.IsDBNull(0) ? string.Empty : reader.GetString(0);
                    string fileName = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
                    string fileType = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
                    string status = reader.IsDBNull(3) ? string.Empty : reader.GetString(3);
                    string accDate = reader.IsDBNull(4) ? string.Empty : reader.GetString(4);
                    string orderNo = reader.IsDBNull(5) ? string.Empty : reader.GetString(5);
                    string fileTs = reader.IsDBNull(6) ? string.Empty : reader.GetString(6);
                    int retryCount = reader.IsDBNull(7) ? 0 : reader.GetInt32(7);
                    string cloudId = reader.IsDBNull(8) ? string.Empty : reader.GetString(8);

                    if (string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(status, "FAILED", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrEmpty(fileKey))
                            state.ProcessedKeys.Add(fileKey);

                        if (string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase) &&
                            IsGloballyUniqueFileName(fileName))
                        {
                            state.ProcessedUniqueNames.Add(fileName);
                        }
                    }
                    else if (retryCount > 0 && !string.IsNullOrEmpty(fileKey))
                    {
                        state.RetryCounts[fileKey] = retryCount;
                    }

                    // Only track Order timestamps & CloudID->AccDate from ORDER/HISTORICAL records (never VOID),
                    // so an out-of-order VoidOrder never blocks its corresponding POSTORDER from inserting into orderdata.
                    if (string.Equals(status, "SUCCESS", StringComparison.OrdinalIgnoreCase) &&
                        (string.Equals(fileType, "ORDER", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(fileType, "HISTORICAL", StringComparison.OrdinalIgnoreCase)))
                    {
                        if (!string.IsNullOrEmpty(orderNo) && !string.IsNullOrEmpty(fileTs))
                        {
                            if (!state.OrderLatestTimestamps.TryGetValue(orderNo, out string existingTs) ||
                                string.CompareOrdinal(fileTs, existingTs) > 0)
                            {
                                state.OrderLatestTimestamps[orderNo] = fileTs;
                            }
                        }

                        if (!string.IsNullOrEmpty(cloudId) && !string.IsNullOrEmpty(accDate))
                        {
                            state.CloudIdToAccDate[cloudId] = accDate;
                        }
                    }
                }
            }
            return state;
        }

        private static HashSet<string> LoadPreExistingOrderKeys(SQLiteConnection conn)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = new SQLiteCommand("SELECT DISTINCT AccDate, OrderNo FROM orderdata", conn))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    string accDate = reader.IsDBNull(0) ? string.Empty : reader.GetString(0)?.Trim();
                    string ordNo = reader.IsDBNull(1) ? string.Empty : reader.GetString(1)?.Trim();
                    if (string.IsNullOrEmpty(ordNo)) continue;

                    set.Add(ordNo);
                    if (!string.IsNullOrEmpty(accDate))
                    {
                        set.Add(BuildScopedOrderKey(accDate, ordNo));
                    }
                }
            }
            return set;
        }

        private static HashSet<string> LoadPreExistingVoidKeys(SQLiteConnection conn)
        {
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var cmd = new SQLiteCommand("SELECT DISTINCT OrderID, CloudID FROM voiddata", conn))
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    string ordId = reader.IsDBNull(0) ? string.Empty : reader.GetString(0)?.Trim();
                    string cid = reader.IsDBNull(1) ? string.Empty : reader.GetString(1)?.Trim();
                    if (!string.IsNullOrEmpty(ordId)) set.Add(ordId);
                    if (!string.IsNullOrEmpty(cid)) set.Add("CID:" + cid);
                }
            }
            return set;
        }

        private void RefreshTotalTrackedCount(SQLiteConnection conn)
        {
            try
            {
                using (var cmd = new SQLiteCommand(
                    "SELECT COUNT(*) FROM processed_files WHERE Status = 'SUCCESS' AND FileType IN ('ORDER', 'VOID', 'HISTORICAL')", conn))
                {
                    object result = cmd.ExecuteScalar();
                    _totalTrackedCount = result != null && result != DBNull.Value ? Convert.ToInt32(result) : 0;
                }
            }
            catch { }
        }

        private static bool IsAlreadyTracked(string filePath, string rootFolder, TrackingState state)
        {
            string fileKey = GetTrackingKey(filePath, rootFolder);
            if (state.ProcessedKeys.Contains(fileKey)) return true;

            string fileName = Path.GetFileName(filePath);
            if (IsGloballyUniqueFileName(fileName) && state.ProcessedUniqueNames.Contains(fileName))
            {
                return true;
            }

            return false;
        }

        private static void MarkTrackedInMemory(
            TrackingState state,
            string fileKey,
            string fileName,
            string orderNo,
            string fileTs,
            string cloudId = null,
            string accDate = null)
        {
            state.ProcessedKeys.Add(fileKey);
            if (IsGloballyUniqueFileName(fileName))
            {
                state.ProcessedUniqueNames.Add(fileName);
            }

            if (!string.IsNullOrWhiteSpace(orderNo) && !string.IsNullOrWhiteSpace(fileTs))
            {
                if (!state.OrderLatestTimestamps.TryGetValue(orderNo, out string existingTs) ||
                    string.CompareOrdinal(fileTs, existingTs) > 0)
                {
                    state.OrderLatestTimestamps[orderNo] = fileTs;
                }
            }

            if (!string.IsNullOrWhiteSpace(cloudId) && !string.IsNullOrWhiteSpace(accDate))
            {
                state.CloudIdToAccDate[cloudId] = accDate;
            }
        }

        private static void RecordProcessedFile(
            SQLiteConnection conn,
            SQLiteTransaction trans,
            string fileKey,
            string fileName,
            string fileType,
            string status,
            string accDate,
            string orderNo,
            string fileTimestamp,
            int retryCount,
            string cloudId = null)
        {
            using (var cmd = new SQLiteCommand(@"
                INSERT OR REPLACE INTO processed_files
                (FileKey, FileName, FileType, Status, AccDate, OrderNo, FileTimestamp, RetryCount, ProcessedAt, CloudID)
                VALUES
                (@FileKey, @FileName, @FileType, @Status, @AccDate, @OrderNo, @FileTimestamp, @RetryCount, @ProcessedAt, @CloudID);", conn, trans))
            {
                cmd.Parameters.AddWithValue("@FileKey", fileKey);
                cmd.Parameters.AddWithValue("@FileName", fileName);
                cmd.Parameters.AddWithValue("@FileType", fileType);
                cmd.Parameters.AddWithValue("@Status", status);
                cmd.Parameters.AddWithValue("@AccDate", accDate ?? string.Empty);
                cmd.Parameters.AddWithValue("@OrderNo", orderNo ?? string.Empty);
                cmd.Parameters.AddWithValue("@FileTimestamp", fileTimestamp ?? string.Empty);
                cmd.Parameters.AddWithValue("@RetryCount", retryCount);
                cmd.Parameters.AddWithValue("@ProcessedAt", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                cmd.Parameters.AddWithValue("@CloudID", cloudId ?? string.Empty);
                cmd.ExecuteNonQuery();
            }
        }

        private static void DeleteByColumn(SQLiteConnection conn, SQLiteTransaction trans, string table, string column, string value)
        {
            using (var cmd = new SQLiteCommand($"DELETE FROM {table} WHERE {column} = @Val", conn, trans))
            {
                cmd.Parameters.AddWithValue("@Val", value);
                cmd.ExecuteNonQuery();
            }
        }

        private static bool OrderHasPayments(SQLiteConnection conn, SQLiteTransaction trans, string orderNo)
        {
            using (var cmd = new SQLiteCommand("SELECT COUNT(*) FROM paymentdata WHERE OrderNo = @OrderNo", conn, trans))
            {
                cmd.Parameters.AddWithValue("@OrderNo", orderNo);
                long cnt = Convert.ToInt64(cmd.ExecuteScalar());
                return cnt > 0;
            }
        }

        private static bool IsIgnoredNonSalesFile(string fileName)
        {
            return fileName.IndexOf("FunctionLog", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   fileName.IndexOf("EndOfDayCashout", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   fileName.IndexOf("ClockIn", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   fileName.IndexOf("ClockOut", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// wBox XML filenames embed a 14-digit timestamp + orderNo + 32-char GUID (e.g. 20261110091844-POSTORDER-000000000001-94F3...XML).
        /// Matching these globally prevents duplicate ingestion across XMLOut\ProcessedFiles and Cloud XML subfolders,
        /// while short generic filenames (e.g., 0001.xml) remain scoped by relative path key.
        /// </summary>
        private static bool IsGloballyUniqueFileName(string fileName)
        {
            if (string.IsNullOrEmpty(fileName) || fileName.Length < 25) return false;
            return fileName.Length >= 14 && long.TryParse(fileName.Substring(0, 14), out _);
        }

        /// <summary>
        /// Non-blocking file reader with exponential backoff to safely handle files still syncing from cloud.
        /// Verifies the file has non-zero length and ends with '>' so truncated downloads are retried next pass.
        /// </summary>
        private static string ReadXmlWithRetry(string filePath, out bool isLockedOrIncomplete)
        {
            isLockedOrIncomplete = false;
            int[] backoffMs = { 50, 100, 200, 400, 800 };

            for (int attempt = 0; attempt <= backoffMs.Length; attempt++)
            {
                try
                {
                    using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        if (fs.Length == 0)
                        {
                            // If a 0-byte file hasn't been touched in > 5s, treat as corrupt so poison-pill isolates it
                            if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(filePath)).TotalSeconds > 5)
                            {
                                isLockedOrIncomplete = false;
                                return "<INVALID_EMPTY_XML";
                            }
                            isLockedOrIncomplete = true;
                        }
                        else
                        {
                            using (var sr = new StreamReader(fs, Encoding.UTF8, detectEncodingFromByteOrderMarks: true))
                            {
                                string text = sr.ReadToEnd();
                                string trimmed = text.TrimEnd();
                                if (trimmed.Length > 0 && trimmed.EndsWith(">", StringComparison.Ordinal))
                                {
                                    isLockedOrIncomplete = false;
                                    return text;
                                }
                                // If file hasn't been written to in > 5s, pass it to XDocument.Parse so poison-pill handles it
                                if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(filePath)).TotalSeconds > 5)
                                {
                                    isLockedOrIncomplete = false;
                                    return text;
                                }
                                isLockedOrIncomplete = true;
                            }
                        }
                    }
                }
                catch (IOException)
                {
                    isLockedOrIncomplete = true;
                }
                catch (UnauthorizedAccessException)
                {
                    isLockedOrIncomplete = true;
                }

                if (attempt < backoffMs.Length)
                {
                    Thread.Sleep(backoffMs[attempt]);
                }
            }

            return null;
        }

        private static List<string> SafeEnumerateXmlFiles(string rootFolder, bool recursive)
        {
            var results = new List<string>();
            if (string.IsNullOrWhiteSpace(rootFolder) || !Directory.Exists(rootFolder))
                return results;

            var dirs = new Stack<string>();
            dirs.Push(rootFolder);

            while (dirs.Count > 0)
            {
                string currentDir = dirs.Pop();
                try
                {
                    foreach (string file in Directory.EnumerateFiles(currentDir, "*.xml", SearchOption.TopDirectoryOnly))
                    {
                        results.Add(file);
                    }
                }
                catch { }

                if (!recursive) continue;

                try
                {
                    foreach (string subDir in Directory.EnumerateDirectories(currentDir))
                    {
                        string folderName = Path.GetFileName(subDir);
                        if (!string.IsNullOrEmpty(folderName) && !ExcludedFolderNames.Contains(folderName))
                        {
                            dirs.Push(subDir);
                        }
                    }
                }
                catch { }
            }

            return results;
        }

        private void MoveFallbackFilesToProcessed(string xmlOutFolder, List<string> committedFiles)
        {
            try
            {
                string processedFolder = Path.Combine(xmlOutFolder, "ProcessedFiles");
                if (!Directory.Exists(processedFolder))
                {
                    Directory.CreateDirectory(processedFolder);
                }

                foreach (string src in committedFiles)
                {
                    try
                    {
                        if (!File.Exists(src)) continue;
                        string dest = Path.Combine(processedFolder, Path.GetFileName(src));
                        if (File.Exists(dest))
                        {
                            File.Delete(dest);
                        }
                        File.Move(src, dest);
                    }
                    catch (Exception exMove)
                    {
                        LogInfo($"Fallback XMLOut move deferred for '{Path.GetFileName(src)}': {exMove.Message}");
                    }
                }
            }
            catch { }
        }

        public static string GetTrackingKey(string filePath, string rootFolder)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(rootFolder))
                {
                    string normRoot = Path.GetFullPath(rootFolder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                      + Path.DirectorySeparatorChar;
                    string normFile = Path.GetFullPath(filePath);
                    if (normFile.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        return normFile.Substring(normRoot.Length).Replace('\\', '/');
                    }
                }

                string folderDate = ExtractDateFromPath(filePath);
                string fileName = Path.GetFileName(filePath);
                return !string.IsNullOrEmpty(folderDate) ? $"{folderDate}/{fileName}" : fileName;
            }
            catch
            {
                return Path.GetFileName(filePath);
            }
        }

        public static string ExtractDateFromPath(string filePath)
        {
            try
            {
                string dir = Path.GetDirectoryName(filePath);
                for (int depth = 0; depth < 3 && !string.IsNullOrEmpty(dir); depth++)
                {
                    string folderName = Path.GetFileName(dir);
                    if (!string.IsNullOrEmpty(folderName))
                    {
                        Match m = FolderDateRegex.Match(folderName);
                        if (m.Success)
                        {
                            string candidate = m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value;
                            if (DateTime.TryParseExact(candidate, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                            {
                                return candidate;
                            }
                        }
                    }
                    dir = Path.GetDirectoryName(dir);
                }
            }
            catch { }

            return string.Empty;
        }

        public static string GetFileSortTimestamp(string filePath)
        {
            try
            {
                string fileName = Path.GetFileName(filePath);
                if (!string.IsNullOrEmpty(fileName) && fileName.Length >= 14 &&
                    long.TryParse(fileName.Substring(0, 14), out _))
                {
                    return fileName.Substring(0, 14);
                }

                string folderDate = ExtractDateFromPath(filePath);
                DateTime lastWrite = File.Exists(filePath) ? File.GetLastWriteTime(filePath) : DateTime.Now;
                if (!string.IsNullOrEmpty(folderDate))
                {
                    return folderDate + lastWrite.ToString("HHmmss");
                }

                return lastWrite.ToString("yyyyMMddHHmmss");
            }
            catch
            {
                return "99999999999999";
            }
        }

        private static decimal ParseDecimal(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0M;
            return decimal.TryParse(value.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal d) ? d : 0M;
        }

        private static int ParseInt(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0;
            if (int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int i)) return i;
            if (decimal.TryParse(value.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out decimal d)) return (int)Math.Round(d);
            return 0;
        }

        private void NotifyBalloon(string title, string message, ToolTipIcon icon)
        {
            try
            {
                _balloonCallback?.Invoke(title, message, icon);
            }
            catch { }
        }

        private void UpdateStatus(string statusText)
        {
            try
            {
                _statusCallback?.Invoke(statusText);
            }
            catch { }
        }

        private void LogInfo(string message)
        {
            WriteLogLine("INFO", message);
        }

        private void LogError(string message, Exception ex = null)
        {
            WriteLogLine("ERROR", ex != null ? $"{message} || {ex.StackTrace}" : message);
            ErrorLogger.LogError($"[CloudSync] {message}");
        }

        private void WriteLogLine(string level, string message)
        {
            try
            {
                string logDir = Path.Combine(Application.StartupPath, "Logs");
                if (!Directory.Exists(logDir))
                {
                    Directory.CreateDirectory(logDir);
                }

                string logFile = Path.Combine(logDir, $"CloudSync_{DateTime.Now:yyyyMMdd}.log");
                lock (_logLock)
                {
                    using (var sw = new StreamWriter(logFile, append: true, encoding: Encoding.UTF8))
                    {
                        sw.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{level}] {message}");
                    }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            StopWatcher();
        }
    }
}
