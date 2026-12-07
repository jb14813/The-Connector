namespace TheConnectorApp;

public partial class Form1
{
    private void StartPing()
    {
        ActiveContext.StartPing();
        SetActionState(ActionState.Stop);
        actionButton.Enabled = true;
        UpdateSessionButtons();
    }

    private void StopPingManually()
    {
        ActiveContext.StopPing();
        SetActionState(ActionState.Ping);
        actionButton.Enabled = true;
        UpdateSessionButtons();
    }

    private void StartWorkingAnimation(string prefix)
    {
        _workingPrefix = prefix;
        _dotIndex = 0;
        UpdateWorkingAnimation();
        animationTimer.Start();
    }

    private void UpdateWorkingAnimation()
    {
        var dots = _workingDots[_dotIndex];
        _dotIndex = (_dotIndex + 1) % _workingDots.Length;
        statusLabel.Text = $"{_workingPrefix} {dots}";
        statusLabel.ForeColor = Color.Goldenrod;
    }

    private void AnimationTimer_Tick(object? sender, EventArgs e)
    {
        UpdateWorkingAnimation();
    }

    private void StopWorkingAnimation()
    {
        animationTimer.Stop();
    }

}
