using System;
using System.Collections.Generic;
using System.Linq;

namespace NINA.Plugin.NightSummary.Data {
    /// <summary>
    /// Matches Live Stack's target names to the session's. Live Stack uses the file-name form
    /// of a name, with characters that Windows does not allow replaced: the target
    /// "IC 59/63" arrives as "IC 59-63".
    /// </summary>
    internal static class LiveStackNames {

        /// <summary>
        /// The session target a live stack belongs to, or null when there is none. The same name
        /// wins over the same file-name form, so "A-1" never takes the stacks of "A/1" when the
        /// session has both.
        /// </summary>
        public static string? Resolve(string? stackTarget, IEnumerable<string> sessionTargets) {
            if (stackTarget == null) return null;
            var targets = sessionTargets.Where(t => t != null).ToList();
            return targets.FirstOrDefault(t => string.Equals(t, stackTarget, StringComparison.OrdinalIgnoreCase))
                ?? targets.FirstOrDefault(t => string.Equals(FileForm(t), FileForm(stackTarget), StringComparison.OrdinalIgnoreCase));
        }

        // Fixed list, not Path.GetInvalidFileNameChars(): that one differs on macOS and Linux.
        // "-" and "_" are the usual replacements, so they count as the same character.
        private static string FileForm(string name) =>
            string.Concat(name.Select(c => c < ' ' || "<>:\"/\\|?*-_".Contains(c) ? '-' : c)).Trim();
    }
}
