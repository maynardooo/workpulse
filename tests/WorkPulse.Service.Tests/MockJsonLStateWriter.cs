using System.Collections.Generic;
using WorkPulse.Core.Domain;
using WorkPulse.Core.Storage;

namespace WorkPulse.Service.Tests;

public sealed class MockJsonLStateWriter : IJsonLStateWriter
{
    private readonly List<StateTransition> _transitions = new();
    private readonly object _lock = new();

    public IReadOnlyList<StateTransition> Transitions
    {
        get
        {
            lock (_lock) { return _transitions.ToList(); }
        }
    }

    public Task WriteTransitionAsync(StateTransition transition, CancellationToken cancellationToken = default)
    {
        lock (_lock) { _transitions.Add(transition); }
        return Task.CompletedTask;
    }

    public Task WriteTransitionsAsync(IReadOnlyList<StateTransition> transitions, CancellationToken cancellationToken = default)
    {
        lock (_lock) { _transitions.AddRange(transitions); }
        return Task.CompletedTask;
    }

    public void Dispose() { }
}