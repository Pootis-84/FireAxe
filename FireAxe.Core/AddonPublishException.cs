using System;
using System.Collections.Generic;

namespace FireAxe;

/// <summary>
/// One or more links the publisher had to create in the game directory could not be created, so
/// those addons would silently stay unmounted. The GUI turns <see cref="Failures"/> into a
/// message; the raw OS reason is kept for the log.
/// </summary>
public class AddonPublishException : Exception
{
    public AddonPublishException(IReadOnlyList<string> failures) : base(string.Join(Environment.NewLine, failures))
    {
        Failures = failures;
    }

    /// <summary>One line per addon that could not be mounted, with the reason.</summary>
    public IReadOnlyList<string> Failures { get; }
}
