using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using UnityEngine;

namespace MTD
{
    // The application. Reads the configuration, then wires the pieces in the order data flows:
    // transport -> main-thread queue -> registry -> eligible tables -> rotation -> display.
    //
    // Nothing is applied piecemeal. Changing the configuration tears all of this down and builds it again.
    public sealed class MtdApp : MonoBehaviour
    {
        const float statusIntervalSeconds = 0.5f;
        const int maxReportedProblems = 50;

        readonly HashSet<string> reportedProblems = new HashSet<string>();
        readonly MtdStatus status = new MtdStatus();

        MainThreadQueue queue;
        IMtdTransport transport;
        NatsMtdTransport colourTransport;
        TConnectTableColours tableColours;
        TConnectMtdClient tConnectClient;
        TableRegistry registry;
        TableIdListSource tableListSource;
        TableIdListSource tConnectTableList;
        RotationController rotation;
        TConnectBoardRotation serverRotation;
        MtdDisplayController display;
        MtdUiLoader.LoadedUi ui;
        GameObject uiRoot;

        int seenRegistryVersion = -1;
        int seenSourceVersion = -1;
        int seenSlotVersion = -1;
        int eligibleCount;
        float nextStatusAt;
        string configurationNote;
        bool built;

        public MtdConfigurationData Configuration { get; private set; }

        static double Now => Time.realtimeSinceStartupAsDouble;

        void Awake()
        {
            Application.runInBackground = true; // A display must keep updating when another window has focus.
            Cursor.visible = false;
        }

        IEnumerator Start()
        {
#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
            if (!Application.isBatchMode)
            {
                var displays = new List<DisplayInfo>();
                Screen.GetDisplayLayout(displays);
                // Unity puts the Windows primary monitor first, even when the player
                // restored a window on another monitor. Moving can take several frames.
                if (displays.Count > 0)
                {
                    DisplayInfo primary = displays[0];
                    if (!Screen.mainWindowDisplayInfo.Equals(primary))
                        yield return Screen.MoveMainWindowTo(primary, Vector2Int.zero);

                    if (!IsDesktopFullscreen(primary))
                    {
                        Screen.SetResolution(primary.width, primary.height, FullScreenMode.FullScreenWindow);
                        // Unity can report the previous window size for several frames.
                        // Allow the scene to start even if the display is unplugged mid-switch.
                        double deadline = Now + 3;
                        while (!IsDesktopFullscreen(primary) && Now < deadline) yield return null;
                    }
                    Debug.Log($"MTD: primary display '{primary.name}', desktop {primary.width}x{primary.height}, player {Screen.width}x{Screen.height} ({Screen.fullScreenMode}).");
                }
            }
#endif
            LoadConfiguration();
            Build();
            yield break;
        }

#if UNITY_STANDALONE_WIN && !UNITY_EDITOR
        static bool IsDesktopFullscreen(DisplayInfo display) =>
            Screen.fullScreenMode == FullScreenMode.FullScreenWindow &&
            Screen.width == display.width && Screen.height == display.height;
#endif

        void OnDestroy()
        {
            Teardown();
        }

        void LoadConfiguration()
        {
            Configuration = MtdConfigurationStore.Load(out MtdConfigurationStore.LoadSource source);
            configurationNote = source switch
            {
                MtdConfigurationStore.LoadSource.Backup => "The configuration file was damaged. The last known good copy was restored.",
                MtdConfigurationStore.LoadSource.Defaults => "No configuration was found. Defaults are in use.",
                _ => null,
            };
        }

        // Saves a new configuration and rebuilds everything from it. Called by the Configuration Menu.
        public void ApplyConfiguration(MtdConfigurationData newConfiguration)
        {
            MtdConfigurationStore.Save(newConfiguration);
            Teardown();
            LoadConfiguration();
            Build();
        }

        void Build()
        {
            MtdConfigurationData config = Configuration;
            queue = new MainThreadQueue();
            reportedProblems.Clear();

            // The MTD UI. As in DDS, orientation is whatever shape the screen is.
            MtdOrientation orientation = Screen.height > Screen.width ? MtdOrientation.Portrait : MtdOrientation.Landscape;
            uiRoot = new GameObject("MTD UI");
            uiRoot.transform.SetParent(transform, false);
            ui = MtdUiLoader.Load(config.display.mtdUi, orientation, config.display.numberOfTables, uiRoot.transform);
            if (ui.Warning != null) Debug.Log($"MTD: {ui.Warning}");

            registry = new TableRegistry(config.tables.tableTimeoutSeconds);
            display = gameObject.AddComponent<MtdDisplayController>();
            display.Initialise(ui.Layout, tableId => registry.TryGet(tableId, out TableState state) ? state.Snapshot : null,
                config.display.useMtdTableUniqueName, tableId => tableColours?.Get(tableId));

            var rotationSettings = new RotationSettings
            {
                SlotCount = ui.Layout.SlotCount,
                Mode = config.switching.mode,
                DwellSeconds = config.switching.dwellTimeSeconds,
                SlotIntervals = config.switching.slotIntervals,
            };

            CreateTransport(config);
            if (tConnectClient != null)
            {
                serverRotation = new TConnectBoardRotation(rotationSettings);
                serverRotation.SlotChanged += OnSlotChanged;
                serverRotation.PagePresented += ui.Layout.pagePresented.Invoke;
            }
            else
            {
                rotation = new RotationController(rotationSettings);
                rotation.SlotChanged += OnSlotChanged;
                rotation.PagePresented += ui.Layout.pagePresented.Invoke;
            }

            seenRegistryVersion = -1;
            seenSourceVersion = -1;
            seenSlotVersion = -1;
            eligibleCount = 0;
            nextStatusAt = 0;
            built = true;

            if (transport != null)
            {
                if (!config.display.demoMode && config.EffectiveTableListSource == TableListSourceKind.ManualEntry)
                {
                    foreach (var entry in config.tables.manualTables)
                        transport.Subscribe(MtdTopics.TableSummary(config.tConnect.siteName, Guid.Parse(entry.tableId)), queue.PostMessage);
                }
                else transport.Subscribe(MtdTopics.TableSummaryFilter(config.tConnect.siteName), queue.PostMessage);
                transport.Start();
                tConnectClient?.Start();
                colourTransport?.Start();
            }
        }

        void CreateTransport(MtdConfigurationData config)
        {
            transport = null;
            tConnectClient = null;
            tConnectTableList = null;

            if (config.display.demoMode)
            {
                var simulation = new SimulatedTransport(config.display.demoTables);
                transport = simulation;
                tableListSource = new TableIdListSource("demo tables");
                tableListSource.SetTables(simulation.TableIds);
                return;
            }

            bool useTConnectList = config.EffectiveTableListSource == TableListSourceKind.TConnect;
            if (useTConnectList)
            {
                tConnectTableList = new TableIdListSource();
                tableListSource = tConnectTableList;
            }
            else
            {
                tableListSource = new TableIdListSource("manual table list");
                tableListSource.SetTables(config.tables.manualTables.ConvertAll(entry => Guid.Parse(entry.tableId)));
            }

            if (!config.tConnect.connect || config.tConnect.url.Length == 0) return;

            MtdConnectionSettings connection = new MtdConnectionSettings
            {
                Host = config.tConnect.url,
                Port = config.tConnect.port,
                Username = config.tConnect.username,
                Password = config.tConnect.password,
                UseTls = config.tConnect.useTLS,
                AllowUntrustedCertificate = config.tConnect.allowUntrustedCertificate,
            };

            if (config.tConnect.useNats)
            {
                NatsMtdTransport nats = new NatsMtdTransport(connection);
                transport = nats;
                if (useTConnectList)
                {
                    tConnectClient = new TConnectMtdClient(nats, config.DeviceId, config.tConnect.mtdName, queue, tConnectTableList);
                }
                if (useTConnectList || config.tables.manualTables.Count > 0)
                {
                    // A denied NATS subscription can close its connection. Keep optional dashboard
                    // colours independent of DDS results and the display's registration.
                    tableColours = new TConnectTableColours(connection);
                    colourTransport = new NatsMtdTransport(connection, "MTD table colours");
                    // Put both sources on the same FIFO so edits received in one frame keep their arrival order.
                    if (useTConnectList) colourTransport.SubscribeSubject(MtdTopics.TableInfoSubject(), queue.PostMessage);
                    else foreach (var entry in config.tables.manualTables)
                        colourTransport.SubscribeSubject(MtdTopics.TableInfoSubject(Guid.Parse(entry.tableId)), queue.PostMessage);
                }
            }
            else
            {
                transport = new MqttMtdTransport(connection);
            }
        }

        void Teardown()
        {
            if (!built) return;
            built = false;

            tConnectClient?.Dispose();
            tConnectClient = null;
            colourTransport?.Dispose();
            colourTransport = null;
            tableColours = null;
            transport?.Dispose();
            transport = null;

            if (rotation != null)
            {
                rotation.SlotChanged -= OnSlotChanged;
                rotation.PagePresented -= ui.Layout.pagePresented.Invoke;
            }
            rotation = null;
            serverRotation = null;

            if (display != null)
            {
                display.Clear();
                Destroy(display);
                display = null;
            }

            if (uiRoot != null) Destroy(uiRoot);
            uiRoot = null;
            ui = null;
        }

        void Update()
        {
            if (!built) return;

            double now = Now;
            queue.Drain(OnTableMessage);
            if (queue.DroppedMessages > 0)
            {
                ReportOnce($"MTD stopped processing messages for a while, and the oldest ones waiting were let go (limit {MainThreadQueue.DefaultMessageLimit}).");
            }

            registry.Tick(now);

            int slotVersion = tConnectClient?.Slots.Version ?? 0;
            if (registry.MembershipVersion != seenRegistryVersion || tableListSource.Version != seenSourceVersion || slotVersion != seenSlotVersion)
            {
                seenRegistryVersion = registry.MembershipVersion;
                seenSourceVersion = tableListSource.Version;
                seenSlotVersion = slotVersion;
                if (serverRotation != null)
                {
                    bool CanShow(Guid id) => registry.TryGet(id, out var state) &&
                        TableSelection.CanDisplay(state, display.CanShow, Configuration.tables.skipClosedTables);
                    eligibleCount = serverRotation.SetEligible(tConnectClient.Slots, tableListSource.OrderedIds, CanShow, now);
                }
                else
                {
                    List<Guid> eligible = TableSelection.GetEligibleOrdered(registry.Tables, tableListSource, display.CanShow, Configuration.tables.skipClosedTables);
                    if (Configuration.switching.mode == SwitchingMode.SlotBySlot)
                        eligible.RemoveAll(id => SlotFor(id) >= ui.Layout.SlotCount);
                    eligibleCount = eligible.Count;
                    rotation.SetEligible(eligible, now, SlotFor);
                }
            }

            if (serverRotation != null) serverRotation.Tick(now);
            else rotation.Tick(now);

            if (Time.unscaledTime >= nextStatusAt)
            {
                nextStatusAt = Time.unscaledTime + statusIntervalSeconds;
                UpdateStatus();
                display.ShowStatus(new MtdStatus { Headline = status.Headline, Details = status.Details });
            }
        }

        int SlotFor(Guid id)
        {
            int index = tableListSource.Position(id);
            int count = ui.Layout.SlotCount;
            if (Configuration.display.demoMode || Configuration.EffectiveTableListSource == TableListSourceKind.TConnect)
                return index % count;
            return Configuration.tables.manualTables[index].SlotIndex(index, count);
        }

        void OnTableMessage(string topic, byte[] payload)
        {
            if (tableColours != null && MtdTopics.TryGetTableInfoId(topic, out _))
            {
                ApplyTableColour(topic, payload);
                return;
            }

            TableSnapshot snapshot = SummaryReader.Read(topic, payload, out MtdTableSummaryMessage message, out string problem);
            if (snapshot == null)
            {
                ReportOnce(problem);
                return;
            }

            if (message.SchemaVersion > MtdTableSummaryMessage.CurrentSchemaVersion)
            {
                ReportOnce($"Table {snapshot.TableName}{snapshot.TableNumber} sends summary version {message.SchemaVersion}; this MTD understands version {MtdTableSummaryMessage.CurrentSchemaVersion} and reads the fields it knows.");
            }

            if (snapshot.Family == GameFamily.Unsupported || snapshot.Family == GameFamily.Blackjack)
            {
                ReportOnce($"Table {snapshot.TableName}{snapshot.TableNumber} is a {snapshot.GameType} table, which MTD does not show.");
            }

            if (snapshot.CurrentResultUnreadable)
            {
                ReportOnce($"Table {snapshot.TableName}{snapshot.TableNumber} sent a latest result MTD cannot read (\"{snapshot.UnreadableCurrentResult}\"). Its current result is shown as unavailable.");
            }

            TableChange change = registry.Apply(snapshot, Now);
            bool colourChanged = tableColours != null && tableColours.ObserveDds(snapshot, change, out problem);
            if (problem != null) ReportOnce(problem);

            // A table that has just appeared is placed by the rotation; only tables already known need refreshing.
            if (change == TableChange.NewResult || change == TableChange.Corrected || change == TableChange.Updated)
            {
                display.RefreshTable(snapshot, change);
            }
            else if (colourChanged) display.RefreshColour(snapshot.TableId);
        }

        void OnSlotChanged(int slot, Guid? tableId)
        {
            TableSnapshot snapshot = null;
            if (tableId.HasValue && registry.TryGet(tableId.Value, out TableState state)) snapshot = state.Snapshot;
            display.SetSlot(slot, snapshot);
        }

        void ApplyTableColour(string subject, byte[] payload)
        {
            if (tableColours.Apply(subject, payload, out Guid id, out string problem)) display.RefreshColour(id);
            if (problem != null) ReportOnce(problem);
        }

        // Each distinct problem is logged once, so a table that keeps sending the same bad message cannot flood the log.
        void ReportOnce(string problem)
        {
            if (reportedProblems.Count >= maxReportedProblems || !reportedProblems.Add(problem)) return;
            Debug.Log($"MTD: {problem}");
        }

        void UpdateStatus()
        {
            MtdConfigurationData config = Configuration;
            status.Headline = BuildHeadline(config);

            StringBuilder details = new StringBuilder(256);
            if (config.display.demoMode)
            {
                details.Append("Demo Mode: ").Append(config.display.demoTables).Append(" simulated tables");
            }
            else if (transport == null)
            {
                details.Append("Not connecting (T-Connect|Connect is off or no URL is set)");
            }
            else
            {
                details.Append(transport.Name).Append(' ').Append(config.tConnect.url).Append(':').Append(config.EffectivePort)
                    .Append(transport.Connected ? "  connected" : "  NOT connected");
                if (config.tConnect.useTLS) details.Append(config.tConnect.allowUntrustedCertificate ? ", TLS with the certificate NOT checked" : ", TLS");

                // Shown whether or not the connection is up: a broker can be reachable and still refuse the subscription.
                string transportProblem = transport.LastError;
                if (transportProblem != null) details.Append(" (").Append(transportProblem).Append(')');
            }

            if (tConnectClient != null)
            {
                details.Append("   |   T-Connect: ").Append(tConnectClient.State);
                if (tConnectClient.State == TConnectAssignmentState.Assigned) details.Append(" as \"").Append(tConnectClient.DisplayName ?? config.tConnect.mtdName).Append('"');
                if (!string.IsNullOrEmpty(tConnectClient.AssignmentCode)) details.Append("  code ").Append(tConnectClient.AssignmentCode);
                if (tConnectClient.TableListProblem != null) details.Append("  (").Append(tConnectClient.TableListProblem).Append(')');
                if (tConnectClient.SlotConfigProblem != null) details.Append("  (").Append(tConnectClient.SlotConfigProblem).Append(')');
            }

            details.Append('\n').Append("Tables: ").Append(tableListSource.Description)
                .Append("   |   reporting ").Append(registry.FreshCount)
                .Append("   |   showable ").Append(eligibleCount)
                .Append("   |   UI: ").Append(ui.DisplayName).Append(", ").Append(ui.Layout.SlotCount).Append(" slots, ")
                .Append(config.switching.mode == SwitchingMode.Pages ? $"pages every {config.switching.dwellTimeSeconds} s" : "independent slot intervals")
                .Append("   |   device ").Append(config.tConnect.deviceId);

            if (ui.Warning != null) details.Append('\n').Append(ui.Warning);
            if (tConnectClient?.Slots.ByNumber.Count > 0)
                details.Append("\nT-Connect manages its numbered slots. Local switching applies to the remaining slots.");
            if (colourTransport?.LastError != null) details.Append("\nT-Connect table colours: ").Append(colourTransport.LastError);
            if (configurationNote != null) details.Append('\n').Append(configurationNote);

            status.Details = details.ToString();
        }

        // The single most useful thing to tell someone looking at the screen, or nothing when tables are showing.
        string BuildHeadline(MtdConfigurationData config)
        {
            if (transport == null)
            {
                return "Not connected. Press C to open the Configuration Menu.";
            }

            string transportProblem = transport.LastError;
            if (!transport.Connected)
            {
                string connecting = $"Connecting to {transport.Name} at {config.tConnect.url}:{config.EffectivePort}";
                return transportProblem == null ? connecting : $"{connecting}\n{Capitalise(transportProblem)}";
            }

            // Connected, but the broker will not let this display have what it asked for.
            if (transportProblem != null)
            {
                return $"Connected to {transport.Name}, but {transportProblem}";
            }

            if (eligibleCount > 0) return "";

            if (tConnectClient != null)
            {
                switch (tConnectClient.State)
                {
                    case TConnectAssignmentState.Assigned:
                        if (tConnectTableList != null && !tConnectTableList.HasList && tConnectClient.Slots.ByNumber.Count == 0)
                            return "Waiting for the table list from T-Connect";
                        break;
                    case TConnectAssignmentState.Conflict:
                        return $"T-Connect refused the name \"{config.tConnect.mtdName}\": it belongs to another device"
                            + (string.IsNullOrEmpty(tConnectClient.AssignmentCode) ? "" : $" (code {tConnectClient.AssignmentCode})");
                    case TConnectAssignmentState.NoReply:
                        return "Waiting for T-Connect: the server is not answering";
                    default:
                        return $"Registering with T-Connect as \"{config.tConnect.mtdName}\""
                            + (string.IsNullOrEmpty(tConnectClient.AssignmentCode) ? "" : $"\nAssignment code {tConnectClient.AssignmentCode}");
                }
            }

            if (!config.display.demoMode && config.EffectiveTableListSource == TableListSourceKind.ManualEntry && tableListSource.Count == 0)
                return "No manual table IDs. Press C and add a DDS table ID under Tables.";
            return "Waiting for tables";
        }

        static string Capitalise(string text)
        {
            return string.IsNullOrEmpty(text) ? text : char.ToUpperInvariant(text[0]) + text.Substring(1);
        }
    }
}
