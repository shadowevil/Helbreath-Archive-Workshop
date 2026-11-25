using Hba.Core;

namespace Hba.Workbench;

// Whiteout entries (hba-lib spec sect. 5): a marker with no content that hides its path in the layers
// below it. Reading Entry.Raw on one throws, so every loop that reads payloads skips them and every
// edit that needs content refuses them here. Deleting one (removing the marker) and renaming one
// (Archive.Move just repaths it) are allowed.
internal static class Whiteouts
{
    internal static bool Is(Entry e) => e.Type == EntryType.Whiteout;

    // The refusal for an edit that needs content: null for any other entry. `action` completes
    // "...has no content to <action>", e.g. "replace" or "edit".
    internal static string? Refuse(Entry e, string action) =>
        Is(e) ? $"'{e.Path}' is a whiteout (it hides that path in lower layers) and has no content to {action}" : null;
}
