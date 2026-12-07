namespace TheConnectorApp;

// A docked companion (Fleet, Copy) that the coordinator can close when a
// sibling opens.
internal interface ICompanionDockMember
{
    void CloseIfOpen();
}

// v7.9.2: shared bookkeeping for the side tabs. Slots are handed out in
// registration order and never renumbered, so Fleet is always slot 0 and Copy
// slot 1 for the life of the process. Enforces "at most one panel open".
// Not thread-safe: all calls happen on the UI thread from controller code.
internal sealed class CompanionDockCoordinator
{
    private readonly List<ICompanionDockMember> _members = new();
    private int _nextSlot;

    public int RegisteredCount => _members.Count;

    public int Register(ICompanionDockMember member)
    {
        ArgumentNullException.ThrowIfNull(member);
        _members.Add(member);
        return _nextSlot++;
    }

    public void Unregister(ICompanionDockMember member) => _members.Remove(member);

    // Called by a member just before it opens: every other member closes so
    // the two panels can never share the sidecar rectangle.
    public void NotifyOpening(ICompanionDockMember opening)
    {
        foreach (var member in _members.ToArray())
        {
            if (!ReferenceEquals(member, opening))
            {
                member.CloseIfOpen();
            }
        }
    }
}
