namespace Mailer.Infrastructure;

/// <summary>
/// Runtime posture of a mail process. <see cref="Local"/> means the process may only use a
/// fake or injected mocked transport with synthetic recipients and loopback/private fixture
/// endpoints. <see cref="Remote"/> means a nonlocal runtime that may use real provider
/// integrations, and must never be authorized by the local-mode guard.
/// </summary>
public enum RuntimeMode
{
    Local,
    Remote
}