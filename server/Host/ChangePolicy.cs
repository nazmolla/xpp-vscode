namespace XppVsCode.Server.Host
{
    /// <summary>
    /// Whether the server may change anything: metadata, labels, projects, models, build output or packages. Asked by the
    /// bridge dispatcher for every action registered as a change and by the tool router for every tool with the Changes trait.
    /// </summary>
    public interface IChangePolicy
    {
        bool ReadOnly { get; }

        /// <summary>Why <paramref name="operation"/> (a tool or bridge action that changes something) is refused; null when it may run.</summary>
        string ChangeDenial(string operation);

        /// <summary>A line for the agent instructions; null when there is nothing to say.</summary>
        string InstructionsNote { get; }
    }

    /// <summary>The default: changes are allowed (each one still passes the write policy, ownership and the agent's scope).</summary>
    public sealed class ChangesAllowed : IChangePolicy
    {
        public bool ReadOnly => false;
        public string ChangeDenial(string operation) => null;
        public string InstructionsNote => null;
    }

    /// <summary>--read-only: tools that change something are not listed and every change is refused.</summary>
    public sealed class ReadOnlyMode : IChangePolicy
    {
        public bool ReadOnly => true;

        public string ChangeDenial(string operation) =>
            (string.IsNullOrEmpty(operation) ? "This operation" : operation) + " is not available: F&O Studio runs read-only, so it reads, explains and "
            + "analyzes metadata but changes nothing (no create, update or delete, labels, project items, models, build or packages). "
            + "Describe the change instead; the user can turn on 'Allow changes' in F&O Studio's settings, which restarts the server with changes allowed.";

        public string InstructionsNote =>
            "READ-ONLY MODE: this server changes nothing; tools that create, update or delete elements, labels or project items, build or package are not listed. "
            + "Explain, analyze and propose changes instead; the user turns on 'Allow changes' in F&O Studio's settings to make them.";
    }
}
