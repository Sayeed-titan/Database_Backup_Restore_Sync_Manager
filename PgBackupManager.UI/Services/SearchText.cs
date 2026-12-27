using System;
using System.Linq;

namespace PgBackupManager.UI.Services;

public static class SearchText
{
    // Every word typed must appear somewhere, in any order: "enrol save" finds fn_dbi_enrolment_save.
    public static bool Matches(string text, string? query) =>
        (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));
}
