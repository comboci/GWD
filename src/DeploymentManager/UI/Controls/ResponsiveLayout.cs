namespace GenericWeb.DeploymentManager.UI.Controls;

internal static class ResponsiveLayout
{
    internal static int Pixels(Control owner, int logical) =>
        (int)Math.Round(logical * Math.Max(96, owner.DeviceDpi) / 96d);

    // Initial placement of an owned utility/dialog is explicitly relative to
    // the owner, not to the system's default modeless window location.
    internal static Rectangle CenteredBounds(Rectangle parent, Size preferred, Rectangle area)
    {
        if (area.Width <= 0 || area.Height <= 0) return new Rectangle(parent.Location, preferred);
        var width = Math.Clamp(preferred.Width, 1, area.Width);
        var height = Math.Clamp(preferred.Height, 1, area.Height);
        return new Rectangle(
            Math.Clamp(parent.Left + (parent.Width - width) / 2, area.Left, area.Right - width),
            Math.Clamp(parent.Top + (parent.Height - height) / 2, area.Top, area.Bottom - height),
            width, height);
    }

    // Keep persisted/operator-selected positions unless the new working area
    // would hide current controls. Recompute the minimum on monitor changes;
    // don't permanently shrink a preferred minimum after using a small display.
    internal static void FitWorkingArea(Form form)
    {
        Size? logicalMinimum = null;
        void Fit(bool centerOnOwner = false)
        {
            if (form.IsDisposed || form.Disposing || !form.IsHandleCreated) return;
            var owner = centerOnOwner && form.StartPosition == FormStartPosition.CenterParent &&
                form.Owner is { IsDisposed: false, Disposing: false, IsHandleCreated: true } parent ? parent : null;
            var scale = Math.Max(96, form.DeviceDpi) / 96d;
            var area = owner is not null ? Screen.FromControl(owner).WorkingArea : Screen.FromHandle(form.Handle).WorkingArea;
            if (area.Width <= 0 || area.Height <= 0) return;
            logicalMinimum ??= new Size((int)Math.Round(form.MinimumSize.Width / scale),
                (int)Math.Round(form.MinimumSize.Height / scale));

            var limits = logicalMinimum.Value;
            var minimum = new Size(Math.Min(Pixels(form, limits.Width), area.Width),
                Math.Min(Pixels(form, limits.Height), area.Height));
            if (form.MinimumSize != minimum) form.MinimumSize = minimum;
            if (form.WindowState != FormWindowState.Normal) return;

            var current = form.Bounds;
            var width = Math.Min(current.Width, area.Width);
            var height = Math.Min(current.Height, area.Height);
            var adjusted = owner is not null
                ? CenteredBounds(owner.WindowState == FormWindowState.Minimized ? area : owner.Bounds, current.Size, area)
                : new Rectangle(Math.Clamp(current.Left, area.Left, area.Right - width),
                    Math.Clamp(current.Top, area.Top, area.Bottom - height), width, height);
            if (adjusted != current) form.Bounds = adjusted;
        }
        form.Shown += (_, _) => Fit(centerOnOwner: true);
        form.DpiChanged += (_, _) =>
        {
            if (!form.IsDisposed && !form.Disposing && form.IsHandleCreated)
                form.BeginInvoke(new Action(() => Fit()));
        };
    }
}
