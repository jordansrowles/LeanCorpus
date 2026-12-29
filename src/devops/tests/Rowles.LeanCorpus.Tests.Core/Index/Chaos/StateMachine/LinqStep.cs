namespace Rowles.LeanCorpus.Tests.Core.Index.Chaos.StateMachine;

/// <summary>One operator of a <see cref="LinqSpec"/>, such as a filter or an order.</summary>
internal sealed record LinqStep(string Name, Func<IQueryable<ModelDocument>, IQueryable<ModelDocument>> Apply);
