using Grpc.Core;
using Microsoft.Extensions.Logging;

namespace GrpcMockServer;

/// <summary>
/// Thread-safe registry holding the registered methods and their stubs. Stubs are evaluated
/// by priority (highest first), then by registration order; the first match wins.
/// </summary>
internal sealed class StubRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (MethodType Type, Type RequestType, Type ResponseType)> _methods =
        new(StringComparer.Ordinal);
    private readonly List<StubDefinition> _stubs = new();
    private bool _sealed;

    /// <summary>Status returned when no stub matches an incoming call.</summary>
    public Status UnmatchedStatus { get; set; } = new(StatusCode.Unimplemented, "no stub matched");

    /// <summary>Receives matcher exceptions thrown during <see cref="FindMatch"/>; null disables that logging.</summary>
    public ILogger? Logger { get; set; }

    /// <summary>Snapshot of every registered method, keyed by full method name.</summary>
    public IReadOnlyDictionary<string, (MethodType Type, Type RequestType, Type ResponseType)> Methods
    {
        get
        {
            lock (_lock)
            {
                return new Dictionary<string, (MethodType Type, Type RequestType, Type ResponseType)>(_methods);
            }
        }
    }

    /// <summary>Distinct full method names that have been registered.</summary>
    public IReadOnlyCollection<string> RegisteredMethods
    {
        get
        {
            lock (_lock)
            {
                return _methods.Keys.ToList().AsReadOnly();
            }
        }
    }

    /// <summary>
    /// Registers a method. Registering the same method again is a no-op; registering it with a
    /// different <see cref="MethodType"/> or request/response type pair throws. After <see cref="Seal"/> only
    /// already-known methods are accepted.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The method is already declared with another method type or request/response types, or the registry is
    /// sealed and the method is unknown.
    /// </exception>
    public void RegisterMethod(string fullMethodName, MethodType type, Type requestType, Type responseType)
    {
        ArgumentNullException.ThrowIfNull(fullMethodName);
        ArgumentNullException.ThrowIfNull(requestType);
        ArgumentNullException.ThrowIfNull(responseType);

        lock (_lock)
        {
            if (_methods.TryGetValue(fullMethodName, out var existing))
            {
                if (existing.Type != type || existing.RequestType != requestType || existing.ResponseType != responseType)
                {
                    throw new InvalidOperationException(
                        $"Method '{fullMethodName}' is already declared as {existing.Type} " +
                        $"({existing.RequestType.FullName} -> {existing.ResponseType.FullName}); " +
                        $"cannot redeclare it as {type} ({requestType.FullName} -> {responseType.FullName}).");
                }

                return;
            }

            if (_sealed)
            {
                var declared = string.Join(", ", _methods.Keys.OrderBy(k => k, StringComparer.Ordinal));
                throw new InvalidOperationException(
                    $"Method '{fullMethodName}' was not declared when the server started, so it cannot be routed. " +
                    $"Declare new methods in StartAsync. Declared methods: [{declared}].");
            }

            _methods[fullMethodName] = (type, requestType, responseType);
        }
    }

    /// <summary>
    /// Freezes the method set. Called once the server has started, because gRPC endpoints are built from
    /// the method set at that point; methods added later could never be routed.
    /// </summary>
    public void Seal()
    {
        lock (_lock)
        {
            _sealed = true;
        }
    }

    /// <summary>Registers a stub, along with its method if it is not yet known.</summary>
    /// <exception cref="InvalidOperationException">The method is already registered with another type.</exception>
    public void Add(StubDefinition stub)
    {
        ArgumentNullException.ThrowIfNull(stub);

        lock (_lock)
        {
            RegisterMethod(stub.FullMethodName, stub.Type, stub.RequestType, stub.ResponseType);
            _stubs.Add(stub);
        }
    }

    /// <summary>Returns the stubs for a method in evaluation order (priority desc, then registration order).</summary>
    public IReadOnlyList<StubDefinition> GetStubs(string fullMethodName)
    {
        lock (_lock)
        {
            return OrderedStubsLocked(fullMethodName).AsReadOnly();
        }
    }

    /// <summary>
    /// Finds the first stub for the method whose <see cref="StubDefinition.Matches"/> accepts the call.
    /// Matchers run outside the registry lock, so a slow or throwing predicate does not block concurrent calls.
    /// A matcher that throws counts as a non-match for its stub; the exception is logged through
    /// <see cref="Logger"/> and the next stub is tried. A matched stub with a <see cref="StubDefinition.RemainingTimes"/>
    /// count is decremented, and removed when the count reaches zero.
    /// </summary>
    /// <param name="fullMethodName">Full gRPC method name.</param>
    /// <param name="request">Request message, or null for a streaming call that has not read one yet.</param>
    /// <param name="headers">Request headers.</param>
    /// <param name="matcherErrors">Optional list that receives one entry per matcher exception, naming the exception type and the stub's matchers.</param>
    /// <returns>The matched stub, or <see langword="null"/> if nothing matched.</returns>
    public StubDefinition? FindMatch(string fullMethodName, object? request, Metadata headers, List<string>? matcherErrors = null)
    {
        List<StubDefinition> candidates;
        lock (_lock)
        {
            candidates = OrderedStubsLocked(fullMethodName).Where(s => s.RemainingTimes is not <= 0).ToList();
        }

        foreach (var stub in candidates)
        {
            if (!TryMatch(stub, fullMethodName, request, headers, matcherErrors))
            {
                continue;
            }

            lock (_lock)
            {
                // The matchers ran unlocked, so another call may have used up or cleared this stub meanwhile.
                if (!_stubs.Contains(stub) || stub.RemainingTimes is <= 0)
                {
                    continue;
                }

                if (stub.RemainingTimes is { } remaining)
                {
                    stub.RemainingTimes = remaining - 1;
                    if (stub.RemainingTimes == 0)
                    {
                        _stubs.Remove(stub);
                    }
                }

                return stub;
            }
        }

        return null;
    }

    /// <summary>
    /// Returns <see cref="UnmatchedStatus"/>, with the matcher exceptions collected by <see cref="FindMatch"/>
    /// appended to its detail so a test sees why a call fell through.
    /// </summary>
    /// <param name="matcherErrors">Entries collected during matching; may be empty.</param>
    /// <returns><see cref="UnmatchedStatus"/> unchanged when there are no entries.</returns>
    public Status UnmatchedStatusFor(IReadOnlyList<string> matcherErrors)
    {
        if (matcherErrors.Count == 0)
        {
            return UnmatchedStatus;
        }

        return new Status(
            UnmatchedStatus.StatusCode,
            $"{UnmatchedStatus.Detail} (matcher exceptions: {string.Join("; ", matcherErrors)})");
    }

    private bool TryMatch(StubDefinition stub, string fullMethodName, object? request, Metadata headers, List<string>? matcherErrors)
    {
        try
        {
            return stub.Matches(request, headers);
        }
        catch (Exception exception)
        {
            var matchers = string.Join(", ", stub.MatcherDescriptions);
            Logger?.LogWarning(
                exception,
                "A matcher for {Method} threw; the stub is treated as non-matching. Matchers: {Matchers}",
                fullMethodName,
                matchers);
            matcherErrors?.Add($"{exception.GetType().Name} in [{matchers}]");
            return false;
        }
    }

    /// <summary>Removes all stub definitions. Registered methods are kept.</summary>
    public void ClearStubs()
    {
        lock (_lock)
        {
            _stubs.Clear();
        }
    }

    private List<StubDefinition> OrderedStubsLocked(string fullMethodName) =>
        _stubs
            .Where(s => s.FullMethodName == fullMethodName)
            .OrderByDescending(s => s.Priority)
            .ToList();
}
