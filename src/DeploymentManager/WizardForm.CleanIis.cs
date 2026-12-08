using GenericWeb.DeploymentManager.Services;

namespace GenericWeb.DeploymentManager;

public sealed partial class WizardForm
{
    private async Task ShowCleanIisInventoryAsync()
    {
        if (!CanNavigateInteractively()) return;
        if (_profile.TargetMode != "Local Server" || !_environment.IsLocalTarget(_profile.TargetHost))
        {
            MessageBox.Show(this, "Clean IIS is available only on the local test server.", "Clean IIS", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _pageActionRunning = true;
        var cleanupStarted = false;
        var cleanupVerified = false;
        try
        {
            UpdateNavigationState();
            var cleanup = new IisGlobalCleanup(_runner, _appData.Root);
            var inventory = await Task.Run(() => cleanup.InspectAsync());
            var physical = await Task.Run(IisInetpubCleanup.Inspect);
            if (inventory.Sites.Length == 0 && inventory.Pools.Length == 0 && physical.Pending == 0)
            {
                cleanupVerified = true;
                AppendLog("[CLEAN IIS] Already empty. " + physical.Breakdown);
                MessageBox.Show(this, "Verified: IIS contains 0 websites, 0 application pools and no remaining inetpub content.\r\n" + physical.Breakdown +
                    "\r\nThe current target selection will be reset to a new dedicated application site.", "Clean IIS", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            // First independent confirmation: show exactly what will be removed.
            using (var preview = new GwdForm { Text = "Clean IIS — confirmation 1 of 2", StartPosition = FormStartPosition.CenterParent, Width = 1000, Height = 700 })
            {
                var banner = new Label
                {
                    Dock = DockStyle.Top, Height = 155, ForeColor = Color.Firebrick,
                    Text = $"TEST SERVER ONLY: {Environment.MachineName}\r\nDelete ALL {inventory.Sites.Length} IIS websites, bindings and {inventory.Pools.Length} application pools, including defaults.\r\nPermanently erase physical content inside {physical.Root}, including wwwroot, custerr, history, logs and temporary files. Detected: {physical.Files} files and {physical.Directories} non-standard folders.\r\nIIS runtime services are temporarily stopped and restored. Outside paths, database servers and certificates are untouched. The configuration backup does not back up physical files."
                };
                var info = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false };
                info.Text = string.Join("\r\n\r\n", inventory.Sites.Select(site =>
                    $"{site.Name} (ID {site.Id})\r\n  Bindings: {string.Join(", ", site.Bindings)}\r\n  " + string.Join("\r\n  ", site.Applications))) +
                    "\r\n\r\nAPPLICATION POOLS\r\n" + string.Join("\r\n", inventory.Pools) +
                    "\r\n\r\nPHYSICAL CONTENT (standard directory shells excluded)\r\n" + physical.Breakdown +
                    "\r\n\r\nSample paths:\r\n" + string.Join("\r\n", physical.RemainingPaths);
                var buttons = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 48, FlowDirection = FlowDirection.RightToLeft };
                var no = new Button { Text = "No — Cancel", AutoSize = true, DialogResult = DialogResult.No };
                var yes = new Button { Text = "Yes — Continue", AutoSize = true, DialogResult = DialogResult.Yes, ForeColor = Color.Firebrick };
                buttons.Controls.AddRange([no, yes]);
                preview.Controls.Add(info);
                preview.Controls.Add(buttons);
                preview.Controls.Add(banner);
                preview.CancelButton = no;
                preview.AcceptButton = no;
                preview.Shown += (_, _) => no.Focus();
                if (preview.ShowDialog(this) != DialogResult.Yes) return;
            }

            // Second independent confirmation: default No, never auto-approved.
            if (MessageBox.Show(this,
                $"FINAL CONFIRMATION — {Environment.MachineName}\r\n\r\nRemove every IIS website, binding and application pool AND permanently delete all eligible physical contents of {physical.Root}?\r\n\r\nThe configuration backup does NOT include the physical files. Outside folders, database servers and certificates will not be deleted. Existing standard IIS directory shells are retained.\r\n\r\nProceed with Clean IIS now?",
                "Clean IIS — confirmation 2 of 2", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;

            cleanupStarted = true;
            CancelIisPageReads();
            CancelBackgroundVerification();
            _v345CleanupCancellation?.Cancel();
            using var progressDialog = new GwdForm
            {
                Text = "Clean IIS — working", StartPosition = FormStartPosition.CenterParent,
                Width = 620, Height = 170, FormBorderStyle = FormBorderStyle.FixedDialog,
                MaximizeBox = false, MinimizeBox = false, ControlBox = false
            };
            var detail = new Label { Dock = DockStyle.Fill, Padding = new Padding(12), Text = "Preparing verified cleanup..." };
            var bar = new ProgressBar { Dock = DockStyle.Bottom, Height = 24, Minimum = 0, Maximum = 100, Style = ProgressBarStyle.Continuous };
            progressDialog.Controls.Add(detail);
            progressDialog.Controls.Add(bar);
            var running = true;
            progressDialog.FormClosing += (_, e) => { if (running) e.Cancel = true; };
            Exception? failure = null;
            string? backup = null;
            var progress = new Progress<(int Percent, string Detail)>(value =>
            {
                if (progressDialog.IsDisposed) return;
                bar.Value = Math.Clamp(value.Percent, 0, 100);
                detail.Text = value.Detail;
                AppendLog("[CLEAN IIS] " + value.Detail);
            });
            progressDialog.Shown += async (_, _) =>
            {
                try { backup = await Task.Run(() => cleanup.ExecuteAsync(inventory, physical, progress)); }
                catch (Exception ex) { failure = ex; }
                finally { running = false; progressDialog.Close(); }
            };
            progressDialog.ShowDialog(this);
            if (failure is not null)
                throw new IOException("Clean IIS did not reach a verified empty inventory. Refresh and inspect IIS and the configuration backup before retrying. " + failure.Message, failure);

            cleanupVerified = true;
            AppendLog("[CLEAN IIS] VERIFIED: 0 websites, 0 application pools, no remaining inetpub content. Configuration backup: " + (backup ?? "not needed"));
            MessageBox.Show(this,
                "Clean IIS completed. Verified: 0 websites, 0 application pools and no remaining inetpub content.\r\nAll website bindings were removed; other processes may still use ports.\r\nCleaned: " + physical.Root + "\r\nConfiguration backup: " + (backup ?? "not needed") + "\r\nOutside folders, databases and certificates were retained. Standard IIS directory shells remain empty at verification; services may generate new logs/history later.\r\nThe current target selection will be reset to a new dedicated application site.",
                "Clean IIS completed", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            AppendLog("[CLEAN IIS] " + SecretRedactor.Redact(ex.Message));
            MessageBox.Show(this, SecretRedactor.Redact(ex.Message), "Clean IIS not completed", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            _pageActionRunning = false;
            if (!IsDisposed && !Disposing)
            {
                if (cleanupStarted || cleanupVerified)
                {
                    // A deleted target must never be treated as an existing
                    // saved IIS selection. Change only the current unsaved profile
                    // after complete verified cleanup, not after partial failure.
                    InvalidateEnvironmentEvidence();
                    InvalidateIisSelectionEvidence();
                    if (cleanupVerified)
                    {
                        SelectNewDedicatedIisTarget();
                        AppendLog("[CLEAN IIS] Next target: new dedicated site, physical folder: " +
                            (string.IsNullOrWhiteSpace(_profile.HostingRoot) ? "(choose application source/name)" : _profile.HostingRoot));
                    }
                    if (_pageIndex == 3) RebuildCurrentPage();
                }
                UpdateNavigationState();
            }
        }
    }
}
