using System;
using System.Collections.Generic;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace HomeAssistantNetDaemon.apps.HassModel.Zyxel
{
    /// <summary>
    /// Watches real internet connectivity from this host and escalates a long
    /// outage. Every <see cref="PingInterval"/> each
    /// <see cref="Targets"/> is pinged (TCP connect fallback when the
    /// platform has no raw-ICMP permission); one success ends the outage.
    /// Once the outage has lasted <see cref="EscalateAfter"/> the APN is
    /// force-enabled (HA switch + router, regardless of the previous
    /// setting), re-checked after <see cref="RetryDelay"/>, and the router
    /// rebooted when it is still down. The clock restarts when a reboot is
    /// triggered, so an unresolved outage repeats the cycle every
    /// <see cref="EscalateAfter"/> instead of staying down for days. While
    /// the router is unreachable (hung box) nothing is reset and the
    /// escalation retries on every tick.
    /// </summary>
    internal sealed class ConnectivityWatchdog
    {
        private static readonly TimeSpan RouterWait = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);
        private const int PingTimeoutMs = 5000;

        private readonly ZyxelRouterService _router;
        private readonly TimeSpan _pingInterval;
        private readonly TimeSpan _escalateAfter;
        private readonly TimeSpan _retryDelay;
        private readonly IReadOnlyList<string> _targets;
        private readonly PrefixedLog _log;

        private DateTime? _downSinceUtc;

        public ConnectivityWatchdog(
            ZyxelRouterService router,
            TimeSpan pingInterval,
            TimeSpan escalateAfter,
            TimeSpan retryDelay,
            IReadOnlyList<string> targets,
            PrefixedLog log)
        {
            _router = router;
            _pingInterval = pingInterval;
            _escalateAfter = escalateAfter;
            _retryDelay = retryDelay;
            _targets = targets;
            _log = log;
        }

        public void Start(CancellationToken ct)
        {
            _ = Task.Run(() => RunAsync(ct), CancellationToken.None);
        }

        private async Task RunAsync(CancellationToken ct)
        {
            _log.Info($"watchdog started — ping every {_pingInterval.TotalMinutes:F0} min, " +
                $"escalate after {_escalateAfter.TotalHours:F0} h without internet");

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (await ProbeAsync(ct).ConfigureAwait(false))
                    {
                        Recover("ping ok");
                    }
                    else
                    {
                        TrackOutage();
                        if (_downSinceUtc is { } since && DateTime.UtcNow - since >= _escalateAfter)
                            await EscalateAsync(DateTime.UtcNow - since, ct).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    _log.Error($"watchdog check failed: {ex.Message}");
                }

                try { await Task.Delay(_pingInterval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }

        private void TrackOutage()
        {
            if (_downSinceUtc is not null) return;
            _downSinceUtc = DateTime.UtcNow;
            _log.Warning($"internet DOWN — no ping reply; rechecking in {_pingInterval.TotalMinutes:F0} min, " +
                $"escalating after {_escalateAfter.TotalHours:F0} h");
        }

        private void Recover(string note)
        {
            if (_downSinceUtc is { } since)
                _log.Info($"internet is back ({note}) — was down for {Format(DateTime.UtcNow - since)}");
            _downSinceUtc = null;
        }

        private async Task EscalateAsync(TimeSpan downFor, CancellationToken ct)
        {
            _log.Warning($"no internet for {Format(downFor)} — escalating: force APN on, " +
                $"recheck in {Format(_retryDelay)}, reboot if still down");

            // 1. APN on no matter what was set before (router + HA switch).
            if (!await WaitForRouterAsync(ct).ConfigureAwait(false))
            {
                // Hung box: the outage clock must NOT restart, the next tick retries.
                _log.Warning("router unreachable — cannot force the APN or reboot; retrying next check");
                return;
            }

            try { await _router.ForceApnOnAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) { _log.Error($"force APN on failed: {ex.Message}"); }

            // 2. Give the redial a minute, then check again.
            try { await Task.Delay(_retryDelay, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }

            if (await ProbeAsync(ct).ConfigureAwait(false))
            {
                Recover("APN force-enable fixed it");
                return;
            }

            // 3. Still down — reboot; the outage clock restarts from now.
            try
            {
                await _router.RebootAsync(ct).ConfigureAwait(false);
                _downSinceUtc = DateTime.UtcNow;
                _log.Warning("reboot triggered — if it is still down in " +
                    $"{_escalateAfter.TotalHours:F0} h the same cycle repeats");
            }
            catch (Exception ex)
            {
                _log.Error($"router reboot failed: {ex.Message} — retrying next check");
            }
        }

        private async Task<bool> WaitForRouterAsync(CancellationToken ct)
        {
            DateTime deadline = DateTime.UtcNow + RouterWait;
            while (DateTime.UtcNow < deadline)
            {
                if (_router.IsConnected) return true;
                try { await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return false; }
            }
            return _router.IsConnected;
        }

        private async Task<bool> ProbeAsync(CancellationToken ct)
        {
            bool icmpUsable = false;
            foreach (string target in _targets)
            {
                try
                {
                    using Ping ping = new();
                    PingReply reply = await ping.SendPingAsync(target, PingTimeoutMs).ConfigureAwait(false);
                    icmpUsable = true;
                    if (reply.Status == IPStatus.Success)
                        return true;
                }
                catch (PingException) { /* no raw-ICMP permission here — the TCP fallback decides */ }
            }

            // ICMP never left the stack (container without the permission):
            // a TCP connect to the same targets proves reachability the same way.
            if (!icmpUsable)
            {
                foreach (string target in _targets)
                {
                    if (await TcpProbeAsync(target, ct).ConfigureAwait(false))
                        return true;
                }
            }

            return false;
        }

        private static async Task<bool> TcpProbeAsync(string host, CancellationToken ct)
        {
            try
            {
                using TcpClient client = new();
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ProbeTimeout);
                await client.ConnectAsync(host, 443, timeout.Token).ConfigureAwait(false);
                return client.Connected;
            }
            catch (SocketException) { return false; }
            catch (OperationCanceledException) { return false; }
            catch (ArgumentNullException) { return false; }
        }

        private static string Format(TimeSpan span) =>
            span.TotalHours >= 1 ? $"{span.TotalHours:F1} h" : $"{span.TotalMinutes:F0} min";
    }
}