using System.Reflection;
using System.Runtime.Loader;

namespace STS2AIAgent.Agent;

/// <summary>
/// Provider contract implemented by a local dev live-frame adapter (e.g. a thin DLL wrapping
/// <c>SpireHost.Obs.Encoding.ObsEncoder</c>) so <c>STS2AIAgent</c> never has to duplicate the
/// 16.5k-line <c>obs-schema-v1</c> encoder or bundle <c>SpireHost.*</c> in the 3-file release.
/// </summary>
/// <remarks>
/// <see cref="CaptureOnGameThread"/> is always invoked inside <c>GameThread.InvokeAsync</c> with a
/// bounded timeout and the turn's <see cref="CancellationToken"/>. Implementations must read live
/// game state without mutating persistent run state and restore any preview state in a
/// <c>finally</c> block (matching <c>FIDELITY.obs.md</c>).
/// </remarks>
internal interface ISpireFrameProvider
{
    SpireFrameEnvelope? CaptureOnGameThread();
}

/// <summary>
/// Optional dynamic loader for a local <c>SpireHost.LiveAdapter</c> assembly.
/// Fails closed when no adapter path is configured, the path is not a local <c>.dll</c>, the file
/// is missing, or the expected entry point (<c>public static class LiveFrameAdapter { public static
/// object? CaptureFrame(); }</c>) is absent.
/// </summary>
internal static class SpireFrameCapture
{
    internal const string DefaultAdapterTypeName = "SpireHost.LiveAdapter.LiveFrameAdapter";
    internal const string DefaultFactoryMethodName = "CaptureFrame";

    /// <summary>
    /// Attempts to bind a game-thread capture delegate from <paramref name="adapterPath"/>.
    /// The adapter exposes a public static <c>CaptureFrame()</c> method returning either a
    /// <see cref="SpireFrameEnvelope"/> or an object with <c>FrameBytes</c> (<c>byte[]</c>),
    /// <c>ActionOptions</c> (enumerable of items with <c>Id</c>, <c>Action</c>, <c>Description</c>,
    /// and optional <c>CardIndex</c>/<c>TargetIndex</c>/<c>OptionIndex</c>/<c>X</c>/<c>Y</c>/<c>Tool</c>),
    /// and optional <c>Character</c> (<c>string?</c>).
    /// </summary>
    /// <remarks>
    /// Keeps the reflection boundary explicit and Godot-free so the offline suite can verify every
    /// fail-closed path without touching <c>sts2.dll</c> or <c>SpireHost.Obs.dll</c>.
    /// </remarks>
    public static bool TryBindAdapter(
        string? adapterPath,
        out ISpireFrameProvider? provider,
        out string? error,
        Assembly? loadContextAnchor = null)
    {
        provider = null;
        if (string.IsNullOrWhiteSpace(adapterPath))
        {
            error = "SpireNet live frame adapter path is not configured (SpireNetAdapterPath).";
            return false;
        }

        var trimmed = adapterPath.Trim();
        if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) || trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            error = "SpireNet live frame adapter path must be a local file, not a network share.";
            return false;
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(trimmed);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            error = $"Invalid SpireNetAdapterPath: {DiagnosticExport.Redact(ex.Message)}";
            return false;
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal) || fullPath.StartsWith("//", StringComparison.Ordinal))
        {
            error = "SpireNet live frame adapter path must be a local file, not a network share.";
            return false;
        }

        if (!string.Equals(Path.GetExtension(fullPath), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            error = "SpireNet live frame adapter path must point to a .dll file.";
            return false;
        }

        if (!File.Exists(fullPath))
        {
            error = $"SpireNet live frame adapter not found: {Path.GetFileName(fullPath)}";
            return false;
        }

        try
        {
            var anchorAlc = loadContextAnchor != null
                ? AssemblyLoadContext.GetLoadContext(loadContextAnchor)
                : null;
            var adapterDir = Path.GetDirectoryName(fullPath) ?? AppContext.BaseDirectory;
            var adapterAlc = new AdapterLoadContext(adapterDir, anchorAlc);
            var assembly = adapterAlc.LoadFromAssemblyPath(fullPath);
            var type = assembly.GetType(DefaultAdapterTypeName, throwOnError: false);
            if (type == null)
            {
                error = $"Adapter assembly does not define {DefaultAdapterTypeName}.";
                return false;
            }

            var method = type.GetMethod(
                DefaultFactoryMethodName,
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: Type.EmptyTypes,
                modifiers: null);
            if (method == null)
            {
                error = $"{DefaultAdapterTypeName} does not define public static {DefaultFactoryMethodName}().";
                return false;
            }

            provider = new ReflectedFrameProvider(method);
            error = null;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Failed to load SpireNet live frame adapter: {ex.GetType().Name}: {DiagnosticExport.Redact(ex.Message)}";
            return false;
        }
    }

    private sealed class AdapterLoadContext : AssemblyLoadContext
    {
        private readonly string _adapterDir;
        private readonly AssemblyLoadContext? _anchorAlc;

        public AdapterLoadContext(string adapterDir, AssemblyLoadContext? anchorAlc)
            : base(name: "STS2AIAgent.SpireNetAdapter", isCollectible: false)
        {
            _adapterDir = adapterDir;
            _anchorAlc = anchorAlc;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.IsNullOrWhiteSpace(assemblyName.Name)) return null;
            // Preserve type identity for game, Godot, and mod assemblies already loaded in the anchor/default ALC.
            if (_anchorAlc != null && _anchorAlc != Default)
            {
                foreach (var loaded in _anchorAlc.Assemblies)
                {
                    if (string.Equals(loaded.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                        return loaded;
                }
            }
            foreach (var loaded in Default.Assemblies)
            {
                if (string.Equals(loaded.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase))
                    return loaded;
            }

            var candidate = Path.Combine(_adapterDir, assemblyName.Name + ".dll");
            return File.Exists(candidate) ? LoadFromAssemblyPath(candidate) : null;
        }
    }

    private sealed class ReflectedFrameProvider : ISpireFrameProvider
    {
        private readonly MethodInfo _capture;

        public ReflectedFrameProvider(MethodInfo capture) => _capture = capture;

        public SpireFrameEnvelope? CaptureOnGameThread()
        {
            object? raw;
            try
            {
                raw = _capture.Invoke(null, parameters: null);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                return null;
            }
            if (raw == null) return null;
            if (raw is SpireFrameEnvelope env) return env;

            var t = raw.GetType();
            var bytes = t.GetProperty("FrameBytes")?.GetValue(raw) as byte[];
            var optionsRaw = t.GetProperty("ActionOptions")?.GetValue(raw) as System.Collections.IEnumerable;
            var character = t.GetProperty("Character")?.GetValue(raw) as string;
            if (bytes == null || bytes.Length == 0 || optionsRaw == null) return null;

            var options = new List<JevOption>();
            foreach (var item in optionsRaw)
            {
                if (item == null) continue;
                var ot = item.GetType();
                var id = ot.GetProperty("Id")?.GetValue(item) as string;
                var action = ot.GetProperty("Action")?.GetValue(item) as string;
                var desc = ot.GetProperty("Description")?.GetValue(item) as string ?? action ?? id ?? string.Empty;
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(action)) return null;
                options.Add(new JevOption
                {
                    Id = id,
                    Action = action,
                    Description = desc,
                    CardIndex = ot.GetProperty("CardIndex")?.GetValue(item) as int?,
                    TargetIndex = ot.GetProperty("TargetIndex")?.GetValue(item) as int?,
                    OptionIndex = ot.GetProperty("OptionIndex")?.GetValue(item) as int?,
                    X = ot.GetProperty("X")?.GetValue(item) as int?,
                    Y = ot.GetProperty("Y")?.GetValue(item) as int?,
                    Tool = ot.GetProperty("Tool")?.GetValue(item) as string
                });
            }

            return options.Count == 0 ? null : new SpireFrameEnvelope(bytes, options, character);
        }
    }
}
