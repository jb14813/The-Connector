namespace TheConnectorApp;

internal enum SelectionSource
{
    Dropdown,
    Fleet,
    // v7.9.4: Copy companion double-click. Same standard TrySelectCsvTailEntry
    // path as Fleet, but Copy rows share visible text per location
    // ("St. George, UT-Copy station") while being distinct devices, so the
    // policy must not switch tabs on duplicate tail text (spec §8.2).
    Copy
}
