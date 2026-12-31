using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>
/// Declares which operations a set of service implementations supports, so that a user interface can leave out what
/// would only be refused.
/// </summary>
/// <remarks>
/// Optional. When no implementation is registered, every operation is assumed to be supported. Declaring an operation
/// unsupported does not authorise or refuse anything: the services still refuse it when it is called.
/// </remarks>
public interface IServiceFeatures
{
    /// <summary>Returns whether the services can carry out the operation.</summary>
    /// <param name="operation">The operation.</param>
    /// <returns><see langword="true"/> when the operation is supported.</returns>
    bool Supports(OperationKind operation);
}
