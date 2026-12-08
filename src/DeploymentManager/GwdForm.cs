namespace GenericWeb.DeploymentManager;

// Application-owned windows share a native icon and keyboard policy.
// Native operating-system dialogs retain their own behavior.
public class GwdForm : Form
{
    private bool _primary;
    public GwdForm()
    {
        ShowInTaskbar = false;
        Icon = GwdUi.WindowIcon;
    }

    internal void MakePrimary()
    {
        _primary = true;
        ShowInTaskbar = true;
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData == Keys.Escape && !_primary && CancelButton is null)
        {
            // Same path as the title-bar X; honor existing FormClosing guards.
            Close();
            return true;
        }
        return base.ProcessDialogKey(keyData);
    }
}
