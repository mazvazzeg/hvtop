namespace hvtop.Native;

internal sealed class Collector : IDisposable
{
    private readonly Options options;
    private readonly CancellationTokenSource inventoryStop = new();
    private readonly InventoryCache<PhysicalDiskInventory> diskInventory = new(
        PhysicalDiskInventory.Empty, TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(5), PhysicalDiskInventory.Load);
    private readonly InventoryCache<SmbInventory> smbInventory = new(
        SmbInventory.Empty, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10), SmbSampler.ReadInventory);
    public bool MissingAdmin { get; }
    public const string AdminWarning = "Not running as Administrator. DiskPart skipped; software RAID, Hyper-V and SMB details may be incomplete.";
    private readonly RollingHistory history;
    private readonly PdhWildcardReader wildcards = new();
    private readonly PdhQuery pdh = new();
    private readonly NetworkSampler network = new();
    private readonly HostCpuSampler hostCpuSampler = new();
    private readonly HyperVVmSampler hyperV = new();
    private readonly HyperVInventory inventory = new();
    private readonly HyperVTopology topology = new();
    private readonly ClusterInventory clusterInventory = new();
    private readonly RemoteCollectorManager remote;
    private readonly Counter memory;
    private readonly Counter memoryAvailableBytes;
    private readonly Counter memoryModifiedBytes;
    private readonly Counter memoryStandbyNormalBytes;
    private readonly Counter memoryStandbyReserveBytes;
    private readonly Counter memoryStandbyCoreBytes;
    private readonly Counter memoryPoolPagedBytes;
    private readonly Counter memoryPoolNonpagedBytes;
    private readonly Counter diskBytes;
    private readonly Counter diskIops;
    private readonly Counter diskQueue;
    private readonly Counter diskLatencySeconds;
    private EventRow[] events = [new(DateTime.Now, "INFO", "hvtop native collector started")];
    private bool networkDiagnosticsLogged;
    private bool physicalDiskDiagnosticsLogged;
    private bool initialDiscoveryComplete;
    private bool discoveryBannerLogged;
    private bool hostsDiscoveryLogged;
    private bool vmsDiscoveryLogged;
    private bool storageDiscoveryLogged;
    private bool networkDiscoveryLogged;
    private bool discoveryCompleteLogged;
    private bool emptyVmInventoryLogged;

    public Collector(Options options)
    {
        this.options = options;
        history = new RollingHistory(options.History);
        remote = new RemoteCollectorManager(options);
        memory = pdh.Add(@"\Memory\% Committed Bytes In Use");
        memoryAvailableBytes = pdh.Add(@"\Memory\Available Bytes");
        memoryModifiedBytes = pdh.Add(@"\Memory\Modified Page List Bytes");
        memoryStandbyNormalBytes = pdh.Add(@"\Memory\Standby Cache Normal Priority Bytes");
        memoryStandbyReserveBytes = pdh.Add(@"\Memory\Standby Cache Reserve Bytes");
        memoryStandbyCoreBytes = pdh.Add(@"\Memory\Standby Cache Core Bytes");
        memoryPoolPagedBytes = pdh.Add(@"\Memory\Pool Paged Bytes");
        memoryPoolNonpagedBytes = pdh.Add(@"\Memory\Pool Nonpaged Bytes");
        diskBytes = pdh.Add(@"\LogicalDisk(_Total)\Disk Bytes/sec");
        diskIops = pdh.Add(@"\LogicalDisk(_Total)\Disk Transfers/sec");
        diskQueue = pdh.Add(@"\LogicalDisk(_Total)\Current Disk Queue Length");
        diskLatencySeconds = pdh.Add(@"\LogicalDisk(_Total)\Avg. Disk sec/Transfer");
        pdh.Collect();
        if (options.LocalCollectors)
        {
            wildcards.Register(NetworkPdhSampler.Counters);
            wildcards.Register(RdmaPdhSampler.Counters);
            wildcards.Register(HyperVNetworkPdhSampler.Counters(HyperVNetworkPdhSampler.Adapter));
            wildcards.Register(HyperVNetworkPdhSampler.Counters(HyperVNetworkPdhSampler.Switch));
            wildcards.Register(HyperVNetworkPdhSampler.Counters(HyperVNetworkPdhSampler.Port));
            wildcards.Register(LogicalDiskSampler.Counters);
            wildcards.Register(PhysicalDiskSampler.Counters);
            wildcards.Register(HyperVVmSampler.Counters);
            wildcards.Register(VirtualDiskCounterSampler.Counters);
            wildcards.Register(VirtualNetworkCounterSampler.Counters);
            wildcards.Register(SmbSampler.Counters);
            wildcards.Collect(true);
        }
        Thread.Sleep(250);
        MissingAdmin = options.LocalCollectors && !ElevationChecker.IsElevated();
        if (MissingAdmin)
        {
            AddEvent("WARN", AdminWarning);
            Console.Error.WriteLine("WARN: " + AdminWarning);
        }
        AddDiscoveryBanner();
    }

    public Snapshot Collect(bool refreshRequested = false)
    {
        if (!options.LocalCollectors)
            return CollectRemoteOnly();

        var sampleStarted = Stopwatch.GetTimestamp();
        var timings = options.DebugCounters ? new List<(string Name, double Ms)>() : null;
        void Mark(string name, long started)
        {
            timings?.Add((name, Stopwatch.GetElapsedTime(started).TotalMilliseconds));
        }

        // Smoke has only one snapshot; normal sampling never waits for discovery.
        diskInventory.Start(refreshRequested, inventoryStop.Token);
        smbInventory.Start(refreshRequested, inventoryStop.Token);
        diskInventory.Poll(options.Smoke, error => AddEvent("WARN", $"Physical disk inventory: {error}"));
        smbInventory.Poll(options.Smoke, error => AddEvent("WARN", $"SMB inventory: {error}"));
        var inventoryRefreshing = diskInventory.Refreshing || smbInventory.Refreshing;

        var stepStarted = Stopwatch.GetTimestamp();
        pdh.Collect();
        var hostCpu = hostCpuSampler.Read();
        if (options.DebugCounters)
            AddDebugCounterEvent("COUNTER HOSTCPU " + hostCpuSampler.LastDiagnostic);
        var committedMemPercent = memory.Read();
        var totalMemBytes = Native.GetPhysicalMemoryBytes();
        var availableMemBytes = memoryAvailableBytes.Read();
        var modifiedMemBytes = memoryModifiedBytes.Read();
        var standbyMemBytes = memoryStandbyNormalBytes.Read() + memoryStandbyReserveBytes.Read() + memoryStandbyCoreBytes.Read();
        var kernelMemBytes = memoryPoolPagedBytes.Read() + memoryPoolNonpagedBytes.Read();
        var inUseMemBytes = totalMemBytes - availableMemBytes;
        var hostMem = ComputePhysicalMemoryPercent(totalMemBytes, inUseMemBytes, committedMemPercent);
        var processMemBytes = inUseMemBytes - kernelMemBytes - modifiedMemBytes;
        var freeMemBytes = availableMemBytes - standbyMemBytes;
        var hostRam = new HostMemoryBreakdown(
            Metric.Bytes(ClampMemoryBytes(inUseMemBytes)),
            Metric.Bytes(ClampMemoryBytes(processMemBytes)),
            Metric.Bytes(ClampMemoryBytes(kernelMemBytes)),
            Metric.Bytes(ClampMemoryBytes(modifiedMemBytes)),
            Metric.Bytes(ClampMemoryBytes(standbyMemBytes)),
            Metric.Bytes(ClampMemoryBytes(freeMemBytes)));
        var hostIo = diskBytes.Read() / 1024 / 1024;
        Mark("host-pdh", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        wildcards.Collect(refreshRequested);
        Mark("wildcard-pdh", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var adapterRates = network.Sample(wildcards);
        var visibleAdapterRates = adapterRates.Where(a => a.IsVisibleAdapter).ToArray();
        var hostNet = visibleAdapterRates.Where(a => a.IsUp).Sum(a => a.TotalBytesPerSecond + a.RdmaTotalBytesPerSecond) / 1024 / 1024;
        Mark("network", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var iops = diskIops.Read();
        var queue = diskQueue.Read();
        var latency = diskLatencySeconds.Read() * 1000;
        Mark("host-disk-pdh", stepStarted);

        var topologyRefreshRequested = false;
        if (refreshRequested)
        {
            stepStarted = Stopwatch.GetTimestamp();
            inventory.RequestRefresh();
            clusterInventory.RequestRefresh();
            topologyRefreshRequested = true;
            networkDiagnosticsLogged = false;
            physicalDiskDiagnosticsLogged = false;
            Mark("refresh-request", stepStarted);
        }

        stepStarted = Stopwatch.GetTimestamp();
        var inventoryResult = inventory.TryRead();
        var clusterResult = clusterInventory.TryRead();
        var inventoryVms = inventoryResult.Vms;
        Mark("inventory-read", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        LogicalDiskSampler.Refresh(wildcards);
        Mark("logical-disk-refresh", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var physicalDisks = PhysicalDiskSampler.Read(wildcards, Environment.MachineName, diskInventory.Current);
        Mark("physical-disk-refresh", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        foreach (var evt in inventoryResult.Events)
            AddEvent(evt.Severity, evt.Message);
        if (!string.IsNullOrWhiteSpace(clusterResult.EventMessage))
            AddEvent(clusterResult.EventSeverity, clusterResult.EventMessage);
        Mark("event-merge", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var host = new HostRow(
            Environment.MachineName,
            HostVersionDetector.Detect(),
            TimeSpan.FromMilliseconds(Environment.TickCount64),
            Metric.Percent(hostCpu),
            $"{Native.GetActiveLogicalProcessorCount()} CPU",
            Metric.Percent(hostMem),
            CapacityFormatter.FormatConfigCapacity(totalMemBytes),
            hostRam,
            Metric.Mbps(hostIo),
            Metric.Mbps(hostNet),
            Status.From(hostCpu, hostMem, latency, queue));
        var hosts = BuildHosts(host, clusterResult.Nodes);
        remote.UpdateTargets(clusterResult.Nodes, host.Name);
        Mark("host-row", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var disks = StorageInventory.Enumerate()
            .Select(storage =>
            {
                var free = storage.TotalBytes > 0 ? 100.0 * storage.FreeBytes / storage.TotalBytes : 0;
                var diskReadIo = LogicalDiskSampler.ReadMbps(storage.CounterKey);
                var diskWriteIo = LogicalDiskSampler.WriteMbps(storage.CounterKey);
                var diskIo = diskReadIo + diskWriteIo;
                var diskReadIopsValue = LogicalDiskSampler.ReadIops(storage.CounterKey);
                var diskWriteIopsValue = LogicalDiskSampler.WriteIops(storage.CounterKey);
                var diskIopsValue = diskReadIopsValue + diskWriteIopsValue;
                var diskQueueDepth = LogicalDiskSampler.QueueDepth(storage.CounterKey);
                var diskLatencyMs = LogicalDiskSampler.LatencyMs(storage.CounterKey);
                var row = new DiskRow(
                    host.Name,
                    storage.DisplayName,
                    CapacityFormatter.FormatPhysicalDiskCapacity(storage.TotalBytes),
                    CapacityFormatter.FormatPhysicalDiskCapacity(storage.TotalBytes - storage.FreeBytes),
                    CapacityFormatter.FormatPhysicalDiskCapacity(storage.FreeBytes),
                    Metric.Percent(free),
                    Metric.Mbps(diskIo),
                    Metric.Mbps(diskReadIo),
                    Metric.Mbps(diskWriteIo),
                    Metric.Iops(diskIopsValue),
                    Metric.Iops(diskReadIopsValue),
                    Metric.Iops(diskWriteIopsValue),
                    Metric.QueueDepth(diskQueueDepth),
                    Metric.Milliseconds(diskLatencyMs),
                    Status.From(10, 100 - free, diskLatencyMs, diskQueueDepth));
                return row;
            })
            .ToArray();
        Mark("storage", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var adapters = visibleAdapterRates
            .Select(a =>
            {
                var throughputMbps = a.IsUp ? (a.TotalBytesPerSecond + a.RdmaTotalBytesPerSecond) / 1024 / 1024 : double.NaN;
                var rxMbps = a.IsUp ? a.ReceivedBytesPerSecond / 1024 / 1024 : double.NaN;
                var txMbps = a.IsUp ? a.SentBytesPerSecond / 1024 / 1024 : double.NaN;
                var rdmaThroughputMbps = a.IsUp ? a.RdmaTotalBytesPerSecond / 1024 / 1024 : double.NaN;
                var rdmaRxMbps = a.IsUp ? a.RdmaReceivedBytesPerSecond / 1024 / 1024 : double.NaN;
                var rdmaTxMbps = a.IsUp ? a.RdmaSentBytesPerSecond / 1024 / 1024 : double.NaN;
                var drops = a.IsUp ? a.DropsPerSecond : double.NaN;
                var row = new NetworkRow(
                    host.Name,
                    a.Name,
                    a.Description,
                    NetworkLinkFormatter.Format(a.LinkSpeedBitsPerSecond, a.IsUp),
                    a.IsUp,
                    a.LinkSpeedBitsPerSecond,
                    Metric.Mbps(throughputMbps),
                    Metric.Mbps(rxMbps),
                    Metric.Mbps(txMbps),
                    Metric.Mbps(rdmaThroughputMbps),
                    Metric.Mbps(rdmaRxMbps),
                    Metric.Mbps(rdmaTxMbps),
                    Metric.Plain(drops),
                    Status.FromNetwork(a.TotalBytesPerSecond + a.RdmaTotalBytesPerSecond, a.LinkSpeedBitsPerSecond, a.IsUp),
                    a.PdhInstance,
                    a.RawReceivedBytesPerSecond,
                    a.RawSentBytesPerSecond,
                    a.PdhReceivedBytesPerSecond,
                    a.PdhSentBytesPerSecond,
                    a.RdmaInstance,
                    a.RdmaReceivedBytesPerSecond,
                    a.RdmaSentBytesPerSecond,
                    a.HyperVInstance,
                    a.HyperVReceivedBytesPerSecond,
                    a.HyperVSentBytesPerSecond);
                return row;
            })
            .ToArray();
        Mark("adapter-rows", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var vms = hyperV.Collect(wildcards, history, host.Name, inventoryVms);
        Mark("vm-counters", stepStarted);
        if (vms.Length == 0 && !inventory.IsRefreshing && !emptyVmInventoryLogged)
        {
            emptyVmInventoryLogged = true;
            AddEvent("INFO", "No Hyper-V VMs detected; VM pane is empty on this host.");
        }

        stepStarted = Stopwatch.GetTimestamp();
        var smb = SmbSampler.Read(wildcards, host.Name, host.Version, host.Uptime, smbInventory.Current);
        Mark("smb", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var vmTopologyResult = topology.TryRead(disks, adapters);
        if (topologyRefreshRequested)
            topology.RequestRefresh();
        topology.RequestCheckpointRefreshIfDue(TimeSpan.FromSeconds(5));
        if (!string.IsNullOrWhiteSpace(vmTopologyResult.EventMessage))
            AddEvent(vmTopologyResult.EventSeverity, vmTopologyResult.EventMessage);
        Mark("topology-read", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var networkSwitches = topology.IsRefreshing && vmTopologyResult.Switches.Length == 0
            ? []
            : BuildNetworkSwitches(host.Name, adapters, vmTopologyResult.Switches);
        if (networkSwitches.Length > 0)
        {
            var switchNet = SumFinite(networkSwitches.Select(networkSwitch => networkSwitch.Throughput.Current));
            host = host with { Net = Metric.Mbps(Math.Max(host.Net.Current, switchNet)) };
            hosts = BuildHosts(host, clusterResult.Nodes);
        }
        Mark("switches", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        MaybeLogNetworkDiagnostics(refreshRequested, adapterRates, adapters, vmTopologyResult.Switches);
        MaybeLogPhysicalDiskDiagnostics(physicalDisks);
        var discovery = BuildDiscoveryProgress(host, vms, disks, adapters, networkSwitches);
        MaybeLogDiscoveryProgress(discovery, host, vms, disks, adapters, networkSwitches);
        Mark("diagnostics-discovery", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        var liveTopology = EnrichTopologyWithLiveStats(vmTopologyResult.Topology)
            .Select(t => t with { HostName = host.Name })
            .ToArray();
        Mark("topology-live-stats", stepStarted);
        if (liveTopology.Length > 0)
        {
            stepStarted = Stopwatch.GetTimestamp();
            var mergedTopology = MergeVmTotalsIntoTopology(vms, liveTopology);
            mergedTopology = mergedTopology.Select(t => history.Apply("vmtopo:" + t.HostName + ":" + t.VmName, t)).ToArray();
            disks = ApplyVmDiskLoadToStorage(disks, mergedTopology);
            vms = ApplyTopologyFallback(vms, mergedTopology);
            host = host with
            {
                Io = Metric.Mbps(Math.Max(host.Io.Current, Math.Max(SumFinite(vms.Select(v => v.Io.Current)), SumFinite(disks.Select(d => d.Io.Current)))))
            };
            host = history.Apply("host:" + host.Name, host);
            hosts = BuildHosts(host, clusterResult.Nodes);
            disks = disks.Select(d => history.Apply("disk:" + d.HostName + ":" + d.Name, d)).ToArray();
            networkSwitches = networkSwitches.Select(n => history.Apply("vswitch:" + n.HostName + ":" + n.Name, n)).ToArray();
            adapters = adapters.Select(n => history.Apply("net:" + n.HostName + ":" + n.Name, n)).ToArray();
            smb = ApplySmbHistory(smb);
            Mark("history-topology", stepStarted);

            stepStarted = Stopwatch.GetTimestamp();
            physicalDisks = physicalDisks.Select(d => history.Apply("pdisk:" + d.HostName + ":" + d.Name, d)).ToArray();
            MergeRemoteTelemetry(ref hosts, ref vms, ref disks, ref physicalDisks, ref networkSwitches, ref adapters, ref smb, ref mergedTopology);
            MaybeAddSpikeEvent(host, disks);
            Mark("remote-events", stepStarted);
            MaybeAddCounterTiming(timings, sampleStarted);
            return WithDebugCounterMetrics(new Snapshot(DateTime.Now, clusterResult.Clusters, hosts, vms, disks, physicalDisks, networkSwitches, adapters, smb.Hosts, smb.Shares, smb.Clients, smb.OpenFiles, events, mergedTopology, !initialDiscoveryComplete, inventory.IsRefreshing || inventoryRefreshing, topology.IsRefreshing, discovery, remote.StatusSummary));
        }

        stepStarted = Stopwatch.GetTimestamp();
        host = history.Apply("host:" + host.Name, host);
        hosts = BuildHosts(host, clusterResult.Nodes);
        liveTopology = liveTopology.Select(t => history.Apply("vmtopo:" + t.HostName + ":" + t.VmName, t)).ToArray();
        disks = disks.Select(d => history.Apply("disk:" + d.HostName + ":" + d.Name, d)).ToArray();
        physicalDisks = physicalDisks.Select(d => history.Apply("pdisk:" + d.HostName + ":" + d.Name, d)).ToArray();
        networkSwitches = networkSwitches.Select(n => history.Apply("vswitch:" + n.HostName + ":" + n.Name, n)).ToArray();
        adapters = adapters.Select(n => history.Apply("net:" + n.HostName + ":" + n.Name, n)).ToArray();
        smb = ApplySmbHistory(smb);
        Mark("history", stepStarted);

        stepStarted = Stopwatch.GetTimestamp();
        MergeRemoteTelemetry(ref hosts, ref vms, ref disks, ref physicalDisks, ref networkSwitches, ref adapters, ref smb, ref liveTopology);
        MaybeAddSpikeEvent(host, disks);
        Mark("remote-events", stepStarted);
        MaybeAddCounterTiming(timings, sampleStarted);
        return WithDebugCounterMetrics(new Snapshot(DateTime.Now, clusterResult.Clusters, hosts, vms, disks, physicalDisks, networkSwitches, adapters, smb.Hosts, smb.Shares, smb.Clients, smb.OpenFiles, events, liveTopology, !initialDiscoveryComplete, inventory.IsRefreshing || inventoryRefreshing, topology.IsRefreshing, discovery, remote.StatusSummary));
    }

    private void MaybeAddCounterTiming(List<(string Name, double Ms)>? timings, long sampleStarted)
    {
        if (timings is null)
            return;

        var total = Stopwatch.GetElapsedTime(sampleStarted).TotalMilliseconds;
        var slow = timings
            .Where(t => t.Ms >= 25)
            .OrderByDescending(t => t.Ms)
            .Take(8)
            .Select(t => $"{t.Name}={t.Ms:N0}ms");
        AddEvent("INFO", $"COUNTERS total={total:N0}ms {string.Join(" ", slow)}");
    }

    private Snapshot WithDebugCounterMetrics(Snapshot snapshot)
    {
        if (!options.DebugCounters)
            return snapshot;

        var lines = BuildDebugCounterMetricLines(snapshot);
        foreach (var line in lines.AsEnumerable().Reverse())
            AddDebugCounterEvent(line);

        return snapshot with { Events = events };
    }

    private static string[] BuildDebugCounterMetricLines(Snapshot snapshot)
    {
        var lines = new List<string>();
        foreach (var host in snapshot.Hosts)
        {
            lines.Add($"METRIC HOST {Id(host.Name)} CPU {Pair(host.Cpu)} MEM {Pair(host.Mem)} RAM.INUSE {Pair(host.Ram.InUse)} RAM.PROC {Pair(host.Ram.Processes)} RAM.KERNEL {Pair(host.Ram.Kernel)} RAM.MOD {Pair(host.Ram.Modified)} RAM.STANDBY {Pair(host.Ram.StandbyCache)} RAM.FREE {Pair(host.Ram.Free)} IO {Pair(host.Io)} NET {Pair(host.Net)} STA {host.Status}");
        }

        foreach (var vm in snapshot.Vms)
        {
            lines.Add($"METRIC VM {Id(vm.HostName)}/{Id(vm.Name)} CPU {Pair(vm.Cpu)} MEM {Pair(vm.Mem)} IO {Pair(vm.Io)} NET {Pair(vm.Net)} IOPS {Pair(vm.Iops)} LAT {Pair(vm.Latency)} RUN {vm.IsRunning} STA {vm.Status}");
        }

        foreach (var disk in snapshot.Disks)
        {
            lines.Add($"METRIC STORAGE {Id(disk.HostName)}/{Id(disk.Name)} FREE {Pair(disk.Free)} IO {Pair(disk.Io)} RIO {Pair(disk.ReadIo)} WIO {Pair(disk.WriteIo)} IOPS {Pair(disk.Iops)} RIOPS {Pair(disk.ReadIops)} WIOPS {Pair(disk.WriteIops)} QD {Pair(disk.QueueDepth)} LAT {Pair(disk.Latency)} STA {disk.Status}");
        }

        foreach (var disk in snapshot.PhysicalDisks)
        {
            lines.Add($"METRIC PDISK {Id(disk.HostName)}/{Id(disk.PhysicalDiskId)} INST {Id(disk.Name)} IO {Pair(disk.Io)} RIO {Pair(disk.ReadIo)} WIO {Pair(disk.WriteIo)} IOPS {Pair(disk.Iops)} RIOPS {Pair(disk.ReadIops)} WIOPS {Pair(disk.WriteIops)} QD {Pair(disk.QueueDepth)} LAT {Pair(disk.Latency)} STA {disk.Status}");
        }

        foreach (var sw in snapshot.NetworkSwitches)
        {
            lines.Add($"METRIC VSWITCH {Id(sw.HostName)}/{Id(sw.Name)} THR {Pair(sw.Throughput)} RX {Pair(sw.Rx)} TX {Pair(sw.Tx)} RDMA {Pair(sw.RdmaThroughput)} RDMA_RX {Pair(sw.RdmaRx)} RDMA_TX {Pair(sw.RdmaTx)} DROPS {Pair(sw.Drops)} STA {sw.Status}");
        }

        foreach (var net in snapshot.Networks)
        {
            lines.Add($"METRIC NET {Id(net.HostName)}/{Id(net.Name)} THR {Pair(net.Throughput)} RX {Pair(net.Rx)} TX {Pair(net.Tx)} RDMA {Pair(net.RdmaThroughput)} RDMA_RX {Pair(net.RdmaRx)} RDMA_TX {Pair(net.RdmaTx)} DROPS {Pair(net.Drops)} STA {net.Status}");
        }

        foreach (var smb in snapshot.SmbHosts)
        {
            lines.Add($"METRIC SMB {Id(smb.HostName)} SHARES {smb.ShareCount} USERS {smb.UserCount} OPEN {smb.OpenFileCount} IO {Pair(smb.Io)} RX {Pair(smb.Rx)} TX {Pair(smb.Tx)} STA {smb.Status}");
        }

        foreach (var share in snapshot.SmbShares)
        {
            lines.Add($"METRIC SMB_SHARE {Id(share.HostName)}/{Id(share.Name)} USERS {share.UserCount} OPEN {share.OpenFileCount} IOPS {Pair(share.Iops)} IO {Pair(share.Io)} RX {Pair(share.Rx)} TX {Pair(share.Tx)} STA {share.Status}");
        }

        foreach (var client in snapshot.SmbClients)
        {
            lines.Add($"METRIC SMB_CLIENT {Id(client.HostName)}/{Id(client.ClientUser)} OPEN {client.OpenFileCount} IO {Pair(client.Io)} RX {Pair(client.Rx)} TX {Pair(client.Tx)} STA {client.Status}");
        }

        foreach (var vm in snapshot.VmTopology)
        {
            foreach (var disk in vm.Disks)
            {
                lines.Add($"METRIC VDISK {Id(vm.HostName)}/{Id(vm.VmName)}/{Id(disk.Name)} IO {Pair(disk.TotalMbps, disk.TotalMbpsMax, Unit.Mbps)} RIO {Pair(disk.ReadMbps, disk.ReadMbpsMax, Unit.Mbps)} WIO {Pair(disk.WriteMbps, disk.WriteMbpsMax, Unit.Mbps)} IOPS {Pair(disk.TotalIops, disk.TotalIopsMax, Unit.Iops)} RIOPS {Pair(disk.ReadIops, disk.ReadIopsMax, Unit.Iops)} WIOPS {Pair(disk.WriteIops, disk.WriteIopsMax, Unit.Iops)}");
            }

            foreach (var nic in vm.Networks)
            {
                lines.Add($"METRIC VNIC {Id(vm.HostName)}/{Id(vm.VmName)}/{Id(nic.Name)} THR {Pair(nic.ThroughputMbps, nic.ThroughputMbpsMax, Unit.Mbps)} RX {Pair(nic.RxMbps, nic.RxMbpsMax, Unit.Mbps)} TX {Pair(nic.TxMbps, nic.TxMbpsMax, Unit.Mbps)}");
            }

            foreach (var checkpoint in vm.Checkpoints)
            {
                lines.Add($"METRIC CHECKPOINT {Id(vm.HostName)}/{Id(vm.VmName)}/{Id(checkpoint.Name)} SIZE {PairMb(checkpoint.SizeMb, checkpoint.SizeMbMax)} CHANGE {PairMb(checkpoint.ChangeMb, checkpoint.ChangeMbMax)}");
            }
        }

        return lines.ToArray();
    }

    private static string Id(string value)
        => string.IsNullOrWhiteSpace(value) ? "(none)" : TrimForEvent(value, 48);

    private static string Pair(Metric metric)
        => Pair(metric.Current, metric.Max, metric.Unit);

    private static string Pair(double current, double max, Unit unit)
        => $"{FmtDebugValue(current, unit)} | {FmtDebugValue(max, unit)}";

    private static string PairMb(double current, double max)
        => $"{FormatDebugMegabytes(current)} | {FormatDebugMegabytes(max)}";

    private static string FmtDebugValue(double value, Unit unit)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            return "n/a";

        return unit switch
        {
            Unit.Percent => $"{value:N0}%",
            Unit.Bytes => FormatDebugBytes(value),
            Unit.Mbps => FormatDebugRate(value),
            Unit.Iops => FormatDebugCompact(value, string.Empty, "k"),
            Unit.Milliseconds => $"{FormatDebugNumber(value)} ms",
            Unit.QueueDepth => Math.Max(0, (int)Math.Round(value, MidpointRounding.AwayFromZero)).ToString(CultureInfo.CurrentCulture),
            _ => FormatDebugNumber(value)
        };
    }

    private static string FormatDebugRate(double megabytesPerSecond)
    {
        var kb = megabytesPerSecond * 1024;
        if (Math.Abs(kb) < 1024)
            return $"{FormatDebugNumber(kb)} KB/s";
        if (Math.Abs(megabytesPerSecond) < 1024)
            return $"{FormatDebugNumber(megabytesPerSecond)} MB/s";
        return $"{FormatDebugNumber(megabytesPerSecond / 1024)} GB/s";
    }

    private static string FormatDebugBytes(double bytes)
    {
        var abs = Math.Abs(bytes);
        if (abs >= 1024d * 1024d * 1024d * 1024d)
            return $"{FormatDebugNumber(bytes / 1024d / 1024d / 1024d / 1024d)} TB";
        if (abs >= 1024d * 1024d * 1024d)
            return $"{FormatDebugNumber(bytes / 1024d / 1024d / 1024d)} GB";
        if (abs >= 1024d * 1024d)
            return $"{FormatDebugNumber(bytes / 1024d / 1024d)} MB";
        return $"{FormatDebugNumber(bytes / 1024d)} KB";
    }

    private static string FormatDebugMegabytes(double megabytes)
    {
        if (double.IsNaN(megabytes) || double.IsInfinity(megabytes))
            return "n/a";

        var abs = Math.Abs(megabytes);
        if (abs >= 1024d * 1024d)
            return $"{FormatDebugNumber(megabytes / 1024d / 1024d)} TB";
        if (abs >= 1024d)
            return $"{FormatDebugNumber(megabytes / 1024d)} GB";
        return $"{FormatDebugNumber(megabytes)} MB";
    }

    private static string FormatDebugCompact(double value, string suffix, string kiloSuffix)
        => Math.Abs(value) >= 1000 ? $"{FormatDebugNumber(value / 1000)}{kiloSuffix}" : $"{FormatDebugNumber(value)}{suffix}";

    private static string FormatDebugNumber(double value)
    {
        var abs = Math.Abs(value);
        if (abs >= 100)
            return value.ToString("0", CultureInfo.CurrentCulture);
        if (abs >= 10)
            return value.ToString("0.0", CultureInfo.CurrentCulture);
        return value.ToString("0.00", CultureInfo.CurrentCulture);
    }

    private void MergeRemoteTelemetry(ref HostRow[] hosts, ref VmRow[] vms, ref DiskRow[] disks, ref PhysicalDiskRow[] physicalDisks, ref NetworkSwitchRow[] networkSwitches, ref NetworkRow[] networks, ref SmbSample smb, ref VmTopologyRow[] topology)
    {
        foreach (var evt in remote.DrainEvents())
            AddEvent(evt.Severity, evt.Message);

        var snapshots = remote.ReadSnapshots();
        if (snapshots.Length == 0)
            return;

        hosts = RemoteCollectorManager.MergeHosts(hosts, snapshots);
        vms = RemoteCollectorManager.MergeVms(vms, snapshots);
        disks = RemoteCollectorManager.MergeDisks(disks, snapshots);
        physicalDisks = RemoteCollectorManager.MergePhysicalDisks(physicalDisks, snapshots);
        networkSwitches = RemoteCollectorManager.MergeNetworkSwitches(networkSwitches, snapshots);
        networks = RemoteCollectorManager.MergeNetworks(networks, snapshots);
        smb = new SmbSample(
            RemoteCollectorManager.MergeSmbHosts(smb.Hosts, snapshots),
            RemoteCollectorManager.MergeSmbShares(smb.Shares, snapshots),
            RemoteCollectorManager.MergeSmbClients(smb.Clients, snapshots),
            RemoteCollectorManager.MergeSmbOpenFiles(smb.OpenFiles, snapshots));
        topology = RemoteCollectorManager.MergeTopology(topology, snapshots);
    }

    private SmbSample ApplySmbHistory(SmbSample smb)
        => new(
            smb.Hosts.Select(row => history.Apply("smbhost:" + row.HostName, row)).ToArray(),
            smb.Shares.Select(row => history.Apply("smbshare:" + row.HostName + ":" + row.Name, row)).ToArray(),
            smb.Clients.Select(row => history.Apply("smbclient:" + row.HostName + ":" + row.ClientUser, row)).ToArray(),
            smb.OpenFiles.Select(row => history.Apply("smbopen:" + row.HostName + ":" + row.Path, row)).ToArray());

    private static double SumFinite(IEnumerable<double> values)
        => values.Where(v => !double.IsNaN(v) && !double.IsInfinity(v)).Sum();

    private static double ClampMemoryBytes(double value)
        => double.IsNaN(value) || double.IsInfinity(value) ? double.NaN : Math.Max(0, value);

    private static double ComputePhysicalMemoryPercent(ulong totalMemBytes, double inUseMemBytes, double fallbackPercent)
    {
        if (totalMemBytes == 0 || double.IsNaN(inUseMemBytes) || double.IsInfinity(inUseMemBytes))
            return fallbackPercent;

        return Math.Clamp(100.0 * ClampMemoryBytes(inUseMemBytes) / totalMemBytes, 0, 100);
    }

    private Snapshot CollectRemoteOnly()
    {
        remote.UpdateTargets([], Environment.MachineName);
        foreach (var evt in remote.DrainEvents())
            AddEvent(evt.Severity, evt.Message);

        var snapshots = remote.ReadSnapshots();
        if (snapshots.Length == 0)
        {
            if (remote.HasTerminalFailure)
                throw new InvalidOperationException($"RDC failed and LDC is disabled: {remote.TerminalFailureSummary}");

            var waiting = new DiscoveryProgress(false, false, false, false, false, 0, 0, 0, 0);
            return WithDebugCounterMetrics(new Snapshot(DateTime.Now, [], [], [], [], [], [], [], [], [], [], [], events, [], true, false, false, waiting, remote.StatusSummary));
        }

        var hosts = RemoteCollectorManager.MergeHosts([], snapshots);
        var vms = RemoteCollectorManager.MergeVms([], snapshots);
        var disks = RemoteCollectorManager.MergeDisks([], snapshots);
        var physicalDisks = RemoteCollectorManager.MergePhysicalDisks([], snapshots);
        var networkSwitches = RemoteCollectorManager.MergeNetworkSwitches([], snapshots);
        var networks = RemoteCollectorManager.MergeNetworks([], snapshots);
        var smbHosts = RemoteCollectorManager.MergeSmbHosts([], snapshots);
        var smbShares = RemoteCollectorManager.MergeSmbShares([], snapshots);
        var smbClients = RemoteCollectorManager.MergeSmbClients([], snapshots);
        var smbOpenFiles = RemoteCollectorManager.MergeSmbOpenFiles([], snapshots);
        var topology = RemoteCollectorManager.MergeTopology([], snapshots);
        var discovery = new DiscoveryProgress(hosts.Length > 0, true, disks.Length > 0, true, true, vms.Length, disks.Length, networks.Count(n => n.IsUp), networkSwitches.Length);
        initialDiscoveryComplete = true;
        return WithDebugCounterMetrics(new Snapshot(DateTime.Now, [], hosts, vms, disks, physicalDisks, networkSwitches, networks, smbHosts, smbShares, smbClients, smbOpenFiles, events, topology, false, false, false, discovery, remote.StatusSummary));
    }

    private static HostRow[] BuildHosts(HostRow localHost, ClusterNodeRow[] clusterNodes)
    {
        if (clusterNodes.Length == 0)
            return [localHost];

        return clusterNodes
            .OrderBy(n => n.Name, StringComparer.OrdinalIgnoreCase)
            .Select(node =>
            {
                if (node.Name.Equals(localHost.Name, StringComparison.OrdinalIgnoreCase)
                    || node.Name.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
                    return localHost with { Status = MergeHostStatus(localHost.Status, node.Status) };

                return new HostRow(
                    node.Name,
                    "n/a",
                    null,
                    Metric.Percent(double.NaN),
                    "n/a CPU",
                    Metric.Percent(double.NaN),
                    "n/a",
                    HostMemoryBreakdown.Empty,
                    Metric.Mbps(double.NaN),
                    Metric.Mbps(double.NaN),
                    node.Status);
            })
            .ToArray();
    }

    private static string MergeHostStatus(string metricStatus, string nodeStatus)
        => nodeStatus.Equals("HOT", StringComparison.OrdinalIgnoreCase) ? "HOT" : metricStatus;

    private NetworkSwitchRow[] BuildNetworkSwitches(string hostName, NetworkRow[] adapters, NetworkSwitchTopologyRow[] switches)
    {
        var hyperVSwitchRates = HyperVNetworkPdhSampler.ReadSwitchRates(wildcards);
        var switchRows = switches.Length > 0
            ? switches
            : hyperVSwitchRates.Count > 0
                ? hyperVSwitchRates.Keys
                    .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                    .Select(name => new NetworkSwitchTopologyRow(
                        name,
                        "Switch",
                        hyperVSwitchRates.Count == 1 ? InferSingleSwitchUplinks(adapters) : [],
                        string.Empty))
                    .ToArray()
            : adapters.Select(adapter => new NetworkSwitchTopologyRow(adapter.Name, "Adapter", [new NetworkUplinkInfo(adapter.Name, adapter.Description, adapter.Link, adapter.IsUp, adapter.LinkSpeedBitsPerSecond)], string.Empty)).ToArray();

        return switchRows
            .OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .Select(switchRow =>
            {
                var uplinks = switchRow.Uplinks
                    .Select(uplink => NetworkTopologyMatcher.MergeWithLive(adapters, uplink, hostName))
                    .Where(adapter => adapter is not null)
                    .Cast<NetworkRow>()
                    .DistinctBy(adapter => adapter.Name, StringComparer.OrdinalIgnoreCase)
                    .ToArray();

                var throughput = uplinks.Sum(a => a.Throughput.Current);
                var rx = uplinks.Sum(a => a.Rx.Current);
                var tx = uplinks.Sum(a => a.Tx.Current);
                var rdmaThroughput = uplinks.Sum(a => a.RdmaThroughput.Current);
                var rdmaRx = uplinks.Sum(a => a.RdmaRx.Current);
                var rdmaTx = uplinks.Sum(a => a.RdmaTx.Current);
                var hasSetMemberCounters = uplinks.Any(a =>
                    !string.IsNullOrWhiteSpace(a.HyperVInstance)
                    && (a.HyperVReceivedBytesPerSecond > 0 || a.HyperVSentBytesPerSecond > 0));
                if (!hasSetMemberCounters && hyperVSwitchRates.TryGetValue(switchRow.Name, out var switchRate))
                {
                    var switchRx = switchRate.ReceivedBytesPerSecond / 1024d / 1024d;
                    var switchTx = switchRate.SentBytesPerSecond / 1024d / 1024d;
                    rx = Math.Max(rx, switchRx);
                    tx = Math.Max(tx, switchTx);
                    throughput = Math.Max(throughput, switchRx + switchTx + rdmaThroughput);
                }
                var drops = uplinks.Sum(a => a.Drops.Current);
                var linkSpeedBitsPerSecond = uplinks.Length > 0
                    ? uplinks.Where(a => a.IsUp).Sum(a => Math.Max(0L, a.LinkSpeedBitsPerSecond))
                    : switchRow.Uplinks.Where(u => u.IsUp).Sum(u => Math.Max(0L, u.LinkSpeedBitsPerSecond));
                var status = switchRow.Uplinks.Length == 0
                    ? Status.FromNetwork(throughput * 1024d * 1024d, linkSpeedBitsPerSecond, throughput > 0)
                    : uplinks.Length == 0 ? (switchRow.Uplinks.All(u => !u.IsUp) ? "OFF" : "OK")
                    : uplinks.All(a => !a.IsUp) ? "OFF"
                    : Status.FromNetwork(throughput * 1024d * 1024d, linkSpeedBitsPerSecond, true);

                return new NetworkSwitchRow(
                    hostName,
                    switchRow.Name,
                    switchRow.SwitchType,
                    switchRow.TeamMode,
                    switchRow.Uplinks,
                    SummarizeLink(switchRow.Uplinks, uplinks),
                    Metric.Mbps(throughput),
                    Metric.Mbps(rx),
                    Metric.Mbps(tx),
                    Metric.Mbps(rdmaThroughput),
                    Metric.Mbps(rdmaRx),
                    Metric.Mbps(rdmaTx),
                    Metric.Plain(drops),
                    status);
            })
            .ToArray();
    }

    private static NetworkUplinkInfo[] InferSingleSwitchUplinks(NetworkRow[] adapters)
        => adapters
            .Where(IsPhysicalUplinkCandidate)
            .Where(adapter => adapter.IsUp)
            .Select(adapter => new NetworkUplinkInfo(adapter.Name, adapter.Description, adapter.Link, adapter.IsUp, adapter.LinkSpeedBitsPerSecond))
            .ToArray();

    private static bool IsPhysicalUplinkCandidate(NetworkRow adapter)
    {
        var text = $"{adapter.Name} {adapter.Description}";
        if (adapter.Name.StartsWith("vEthernet", StringComparison.OrdinalIgnoreCase))
            return false;
        if (adapter.Description.Contains("Hyper-V Virtual", StringComparison.OrdinalIgnoreCase))
            return false;
        if (text.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
            || text.Contains("VPN", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Tunnel", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Miniport", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Loopback", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
            return false;

        return adapter.IsUp || adapter.LinkSpeedBitsPerSecond > 0 || adapter.Link.Equals("DOWN", StringComparison.OrdinalIgnoreCase);
    }

    private static string SummarizeLink(NetworkUplinkInfo[] topologyUplinks, NetworkRow[] liveUplinks)
    {
        if (liveUplinks.Length > 0)
        {
            if (liveUplinks.All(a => !a.IsUp))
                return "DOWN";

            var upLinks = liveUplinks.Where(a => a.IsUp).ToArray();
            var distinct = upLinks.Select(a => a.Link).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (distinct.Length == 1)
                return upLinks.Length == 1 ? distinct[0] : $"{upLinks.Length}x{distinct[0]}";

            return "MIXED";
        }

        if (topologyUplinks.Length == 0)
            return "n/a";

        if (topologyUplinks.All(a => !a.IsUp))
            return "DOWN";

        var topologyUp = topologyUplinks.Where(a => a.IsUp).ToArray();
        var distinctTopology = topologyUp.Select(a => a.Link).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (distinctTopology.Length == 1)
            return topologyUp.Length == 1 ? distinctTopology[0] : $"{topologyUp.Length}x{distinctTopology[0]}";

        return "MIXED";
    }

    private static VmRow[] ApplyTopologyFallback(VmRow[] vms, VmTopologyRow[] topology)
    {
        var topologyMap = topology.ToDictionary(t => $"{t.HostName}\0{t.VmName}", StringComparer.OrdinalIgnoreCase);
        return vms.Select(vm =>
        {
            if (!topologyMap.TryGetValue($"{vm.HostName}\0{vm.Name}", out var topo) || topo.Disks.Length == 0)
                return vm;

            var io = SumFinite(topo.Disks.SelectMany(d => new[] { d.ReadMbps, d.WriteMbps }));
            var iops = SumFinite(topo.Disks.SelectMany(d => new[] { d.ReadIops, d.WriteIops }));
            return vm with
            {
                Io = (vm.Io.Current <= 0 && io > 0) ? Metric.Mbps(io) with { Max = Math.Max(vm.Io.Max, io) } : vm.Io,
                Iops = (vm.Iops.Current <= 0 && iops > 0) ? Metric.Iops(iops) with { Max = Math.Max(vm.Iops.Max, iops) } : vm.Iops
            };
        }).ToArray();
    }

    private static VmTopologyRow[] MergeVmTotalsIntoTopology(VmRow[] vms, VmTopologyRow[] topology)
    {
        var vmMap = vms.ToDictionary(v => $"{v.HostName}\0{v.Name}", StringComparer.OrdinalIgnoreCase);
        return topology.Select(vm =>
        {
            if (!vmMap.TryGetValue($"{vm.HostName}\0{vm.VmName}", out var liveVm) || vm.Disks.Length == 0)
                return vm;

            var diskIo = SumFinite(vm.Disks.SelectMany(d => new[] { d.ReadMbps, d.WriteMbps }));
            var diskIops = SumFinite(vm.Disks.SelectMany(d => new[] { d.ReadIops, d.WriteIops }));
            if (diskIo > 0 || diskIops > 0)
                return vm;

            if (liveVm.Io.Current <= 0 && liveVm.Iops.Current <= 0)
                return vm;

            if (vm.Disks.Length == 1)
            {
                var only = vm.Disks[0];
                return vm with
                {
                    Disks =
                    [
                        only with
                        {
                            ReadMbps = liveVm.Io.Current * 0.25,
                            WriteMbps = liveVm.Io.Current * 0.75,
                            ReadIops = liveVm.Iops.Current * 0.25,
                            WriteIops = liveVm.Iops.Current * 0.75
                        }
                    ]
                };
            }

            var equalIo = liveVm.Io.Current / vm.Disks.Length;
            var equalIops = liveVm.Iops.Current / vm.Disks.Length;
            return vm with
            {
                Disks = vm.Disks.Select(d => d with
                {
                    ReadMbps = equalIo * 0.25,
                    WriteMbps = equalIo * 0.75,
                    ReadIops = equalIops * 0.25,
                    WriteIops = equalIops * 0.75
                }).ToArray()
            };
        }).ToArray();
    }

    private VmTopologyRow[] EnrichTopologyWithLiveStats(VmTopologyRow[] topology)
    {
        if (topology.Length == 0) return topology;
        var liveDisks = VirtualDiskCounterSampler.Read(wildcards);
        var liveNetworks = VirtualNetworkCounterSampler.Read(wildcards);
        return topology.Select(vm => vm with
        {
            Disks = vm.Disks.Select(disk =>
            {
                var stats = HyperVNaming.ResolveDiskStats(liveDisks, disk.Path, disk.Name) ?? new VirtualDiskStats(0, 0, 0, 0);
                return disk with
                {
                    ReadMbps = stats.ReadMbps,
                    ReadIops = stats.ReadIops,
                    WriteMbps = stats.WriteMbps,
                    WriteIops = stats.WriteIops
                };
            }).ToArray(),
            Networks = vm.Networks.Select(adapter =>
            {
                var stats = HyperVNaming.ResolveNetworkStats(liveNetworks, vm.VmName, adapter.Name, vm.Networks.Length == 1) ?? new VirtualNetworkStats(0, 0);
                return adapter with
                {
                    RxMbps = stats.RxMbps,
                    TxMbps = stats.TxMbps
                };
            }).ToArray(),
            Checkpoints = EnsureActiveCheckpointRows(vm.Checkpoints, vm.Disks).Select(checkpoint => checkpoint with
            {
                SizeMb = ReadCheckpointSizeMb(checkpoint.Path)
            }).ToArray()
        }).ToArray();
    }

    private static VmCheckpointRow[] EnsureActiveCheckpointRows(VmCheckpointRow[] checkpoints, VDiskRow[] disks)
    {
        var activeRows = disks
            .Where(disk => disk.Path.EndsWith(".avhdx", StringComparison.OrdinalIgnoreCase))
            .Select(disk => new VmCheckpointRow("Now / Active differencing disk", string.Empty, disk.Path, string.Empty, DateTime.MinValue));

        return checkpoints
            .Concat(activeRows)
            .Where(row => !string.IsNullOrWhiteSpace(row.Name) || !string.IsNullOrWhiteSpace(row.Path))
            .DistinctBy(row => string.IsNullOrWhiteSpace(row.Path) ? $"checkpoint:{row.Name}:{row.Created:O}" : $"path:{row.Path}", StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static double ReadCheckpointSizeMb(string path)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return 0;

            return new FileInfo(path).Length / 1024d / 1024d;
        }
        catch
        {
            return 0;
        }
    }

    private DiskRow[] ApplyVmDiskLoadToStorage(DiskRow[] disks, VmTopologyRow[] topology)
    {
        var byStorage = topology
            .SelectMany(vm => vm.Disks.Select(disk => new { vm.HostName, Disk = disk }))
            .GroupBy(d => $"{d.HostName}\0{d.Disk.StorageName}", StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => new
                {
                    Io = SumFinite(g.SelectMany(d => new[] { d.Disk.ReadMbps, d.Disk.WriteMbps })),
                    Iops = SumFinite(g.SelectMany(d => new[] { d.Disk.ReadIops, d.Disk.WriteIops }))
                },
                StringComparer.OrdinalIgnoreCase);

        return disks.Select(disk =>
        {
            if (!byStorage.TryGetValue($"{disk.HostName}\0{disk.Name}", out var totals))
                return disk;

            var ioCurrent = MaxFinite(disk.Io.Current, totals.Io);
            var ioMax = MaxFinite(disk.Io.Max, ioCurrent);
            var iopsCurrent = MaxFinite(disk.Iops.Current, totals.Iops);
            var iopsMax = MaxFinite(disk.Iops.Max, iopsCurrent);
            return disk with
            {
                Io = Metric.Mbps(ioCurrent) with { Max = ioMax },
                Iops = Metric.Iops(iopsCurrent) with { Max = iopsMax }
            };
        }).ToArray();
    }

    private void MaybeAddSpikeEvent(HostRow host, DiskRow[] disks)
    {
        if (host.Cpu.Current >= 85)
            AddEvent("WARN", $"Host CPU hot at {host.Cpu.Current:N0}%");

        var hotDisk = disks.FirstOrDefault(d => d.Latency.Current >= 25);
        if (hotDisk is not null)
            AddEvent("WARN", $"{hotDisk.Name} latency hot at {hotDisk.Latency.Current:N1} ms");
    }

    private DiscoveryProgress BuildDiscoveryProgress(
        HostRow host,
        VmRow[] vms,
        DiskRow[] disks,
        NetworkRow[] adapters,
        NetworkSwitchRow[] networkSwitches)
    {
        var hostsReady = !string.IsNullOrWhiteSpace(host.Name);
        var vmsReady = !inventory.IsRefreshing;
        var storageReady = disks.Length > 0;
        var networkReady = !topology.IsRefreshing;
        var complete = hostsReady && vmsReady && storageReady && networkReady;

        if (complete)
            initialDiscoveryComplete = true;

        return new DiscoveryProgress(
            hostsReady,
            vmsReady,
            storageReady,
            networkReady,
            complete,
            vms.Length,
            disks.Length,
            adapters.Count(a => a.IsUp),
            networkSwitches.Length);
    }

    private void AddDiscoveryBanner()
    {
        if (discoveryBannerLogged)
            return;

        discoveryBannerLogged = true;
        AddEvent("INFO", "Please wait, discovering inventory and topology....");
        AddEvent("INFO", "Hosts...");
        AddEvent("INFO", "VMs...");
        AddEvent("INFO", "Storage...");
        AddEvent("INFO", "Network...");
    }

    private void MaybeLogDiscoveryProgress(
        DiscoveryProgress discovery,
        HostRow host,
        VmRow[] vms,
        DiskRow[] disks,
        NetworkRow[] adapters,
        NetworkSwitchRow[] networkSwitches)
    {
        if (discovery.HostsReady && !hostsDiscoveryLogged)
        {
            hostsDiscoveryLogged = true;
            AddEvent("INFO", $"Discovery Hosts: {host.Name}");
        }

        if (discovery.StorageReady && !storageDiscoveryLogged)
        {
            storageDiscoveryLogged = true;
            var storageNames = string.Join(", ", disks.Select(d => d.Name).Take(8));
            AddEvent("INFO", $"Discovery Storage: {disks.Length} target(s): {storageNames}");
        }

        if (discovery.VmsReady && !vmsDiscoveryLogged)
        {
            vmsDiscoveryLogged = true;
            AddEvent("INFO", $"Discovery VMs: {vms.Length} VM(s)");
        }

        if (discovery.NetworkReady && !networkDiscoveryLogged)
        {
            networkDiscoveryLogged = true;
            AddEvent("INFO", $"Discovery Network: {networkSwitches.Length} network target(s), {adapters.Length} adapter(s)");
        }

        if (discovery.Complete && !discoveryCompleteLogged)
        {
            discoveryCompleteLogged = true;
            AddEvent("INFO", "Discovery complete.");
        }
    }

    private void MaybeLogNetworkDiagnostics(bool refreshRequested, AdapterRate[] adapterRates, NetworkRow[] adapters, NetworkSwitchTopologyRow[] switches)
    {
        if (!refreshRequested && (networkDiagnosticsLogged || (switches.Length == 0 && adapterRates.Length == 0)))
            return;

        networkDiagnosticsLogged = true;
        var hardware = adapterRates.Where(a => a.IsVisibleAdapter).ToArray();
        var upHardware = hardware.Count(a => a.IsUp);
        var totalHardwareMbps = hardware.Sum(a => a.TotalBytesPerSecond) / 1024d / 1024d;
        var totalRdmaHardwareMbps = hardware.Sum(a => a.RdmaTotalBytesPerSecond) / 1024d / 1024d;
        var pdhRates = NetworkPdhSampler.LastRates;
        var pdhMatched = adapterRates.Count(a => !string.IsNullOrWhiteSpace(a.PdhInstance));
        var rdmaRates = RdmaPdhSampler.LastRates;
        var rdmaMatched = adapterRates.Count(a => !string.IsNullOrWhiteSpace(a.RdmaInstance));
        AddEvent("INFO", $"NETDIAG live={adapterRates.Length} visible={hardware.Length} up={upHardware} sw={switches.Length} pdh={pdhRates.Length} matched={pdhMatched} rdma={rdmaRates.Length} rdmaMatched={rdmaMatched} throughput={totalHardwareMbps:0.00} MB/s rdmaThroughput={totalRdmaHardwareMbps:0.00} MB/s");

        foreach (var pdh in pdhRates
                     .OrderByDescending(p => p.ReceivedBytesPerSecond + p.SentBytesPerSecond)
                     .Take(8))
        {
            AddEvent(
                "INFO",
                $"NETPDH inst='{TrimForEvent(pdh.Instance, 48)}' rx={pdh.ReceivedBytesPerSecond / 1024d / 1024d:0.00} tx={pdh.SentBytesPerSecond / 1024d / 1024d:0.00} MB/s");
        }

        foreach (var rdma in rdmaRates
                     .OrderByDescending(p => p.ReceivedBytesPerSecond + p.SentBytesPerSecond)
                     .Take(8))
        {
            AddEvent(
                "INFO",
                $"NETRDMA inst='{TrimForEvent(rdma.Instance, 48)}' rx={rdma.ReceivedBytesPerSecond / 1024d / 1024d:0.00} tx={rdma.SentBytesPerSecond / 1024d / 1024d:0.00} MB/s");
        }

        foreach (var family in HyperVNetworkPdhSampler.Read(wildcards))
        {
            var active = family.Rates.Count(r => r.TotalBytesPerSecond > 0 || r.ReceivedBytesPerSecond > 0 || r.SentBytesPerSecond > 0);
            AddEvent("INFO", $"NETVSW family='{family.Name}' instances={family.Rates.Length} active={active}");
            foreach (var rate in family.Rates.OrderByDescending(r => Math.Max(r.TotalBytesPerSecond, r.ReceivedBytesPerSecond + r.SentBytesPerSecond)).Take(6))
            {
                AddEvent(
                    "INFO",
                    $"NETVSW family='{family.Name}' inst='{TrimForEvent(rate.Instance, 44)}' total={rate.TotalBytesPerSecond / 1024d / 1024d:0.00} rx={rate.ReceivedBytesPerSecond / 1024d / 1024d:0.00} tx={rate.SentBytesPerSecond / 1024d / 1024d:0.00} MB/s");
            }
        }

        foreach (var adapter in adapterRates
                     .OrderByDescending(a => a.IsHardwareInterface)
                     .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                     .Take(10))
        {
            AddEvent(
                "INFO",
                $"NETIF name='{TrimForEvent(adapter.Name, 28)}' desc='{TrimForEvent(adapter.Description, 42)}' guid='{adapter.InterfaceId}' hw={adapter.IsHardwareInterface} visible={adapter.IsVisibleAdapter} up={adapter.IsUp} link={NetworkLinkFormatter.Format(adapter.LinkSpeedBitsPerSecond, adapter.IsUp)} rx={adapter.ReceivedBytesPerSecond / 1024d / 1024d:0.00} tx={adapter.SentBytesPerSecond / 1024d / 1024d:0.00} rawRx={adapter.RawReceivedBytesPerSecond / 1024d / 1024d:0.00} rawTx={adapter.RawSentBytesPerSecond / 1024d / 1024d:0.00} pdh='{TrimForEvent(adapter.PdhInstance, 32)}' pdhRx={adapter.PdhReceivedBytesPerSecond / 1024d / 1024d:0.00} pdhTx={adapter.PdhSentBytesPerSecond / 1024d / 1024d:0.00} hv='{TrimForEvent(adapter.HyperVInstance, 32)}' hvRx={adapter.HyperVReceivedBytesPerSecond / 1024d / 1024d:0.00} hvTx={adapter.HyperVSentBytesPerSecond / 1024d / 1024d:0.00} rdma='{TrimForEvent(adapter.RdmaInstance, 32)}' rdmaRx={adapter.RdmaReceivedBytesPerSecond / 1024d / 1024d:0.00} rdmaTx={adapter.RdmaSentBytesPerSecond / 1024d / 1024d:0.00} MB/s");
        }

        foreach (var switchRow in switches.Take(4))
        {
            AddEvent("INFO", $"NETSW '{switchRow.Name}' type={switchRow.SwitchType} team={switchRow.TeamMode} uplinks={switchRow.Uplinks.Length}");
            foreach (var uplink in switchRow.Uplinks.Take(6))
            {
                var match = NetworkTopologyMatcher.MatchAdapter(adapters, uplink.Name, uplink.Description);
                AddEvent(
                    match is null ? "WARN" : "INFO",
                    $"NETMAP sw='{TrimForEvent(switchRow.Name, 18)}' uplink='{TrimForEvent(uplink.Name, 28)}' desc='{TrimForEvent(uplink.Description, 36)}' -> {(match is null ? "NO MATCH" : $"'{TrimForEvent(match.Name, 28)}' rx={match.Rx.Current:0.00} tx={match.Tx.Current:0.00} pdh='{TrimForEvent(match.PdhInstance, 28)}'")}");
            }
        }
    }

    private static double MaxFinite(double left, double right)
    {
        var leftFinite = !double.IsNaN(left) && !double.IsInfinity(left);
        var rightFinite = !double.IsNaN(right) && !double.IsInfinity(right);
        return (leftFinite, rightFinite) switch
        {
            (true, true) => Math.Max(left, right),
            (true, false) => left,
            (false, true) => right,
            _ => double.NaN
        };
    }

    private void MaybeLogPhysicalDiskDiagnostics(PhysicalDiskRow[] disks)
    {
        if (physicalDiskDiagnosticsLogged || disks.Length == 0 || diskInventory.Refreshing || diskInventory.Current == PhysicalDiskInventory.Empty)
            return;

        physicalDiskDiagnosticsLogged = true;
        foreach (var evt in diskInventory.Current.BuildDiagnostics(disks))
            AddEvent(evt.Severity, evt.Message);
    }

    private static string TrimForEvent(string value, int max)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        value = value.Trim();
        return value.Length <= max ? value : value[..max];
    }

    private void AddEvent(string severity, string message)
    {
        if (events.FirstOrDefault()?.Message == message && DateTime.Now - events[0].At < TimeSpan.FromSeconds(30))
            return;

        RdcLog.Info($"{severity} {message}");
        events = events.Prepend(new EventRow(DateTime.Now, severity, message)).Take(200).ToArray();
    }

    private void AddDebugCounterEvent(string message)
    {
        DebugCounterLog.Info(message);
        events = events.Prepend(new EventRow(DateTime.Now, "INFO", message)).Take(200).ToArray();
    }

    public void Dispose()
    {
        inventoryStop.Cancel();
        inventoryStop.Dispose();
        remote.Dispose();
        hostCpuSampler.Dispose();
        wildcards.Dispose();
        pdh.Dispose();
    }
}

