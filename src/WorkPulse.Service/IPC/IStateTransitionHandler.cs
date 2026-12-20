using System.Threading;
using WorkPulse.Core.Domain;

namespace WorkPulse.Service.IPC;

/// <summary>
/// Handler untuk event transisi state yang dikirim Agen via Named Pipe.
/// Implementasi memanggil StateMachine.ApplyAgentEvent.
/// </summary>
public interface IStateTransitionHandler
{
    Task HandleAsync(StateTransitionEvent transitionEvent, CancellationToken cancellationToken = default);
}