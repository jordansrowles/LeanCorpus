using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;

namespace Rowles.LeanCorpus.Server.Abstractions.Services;

/// <summary>Provides bounded, read-only inspection operations.</summary>
public interface IInspectionService
{
    /// <summary>Inspects an index resource.</summary>
    ValueTask<ServiceResult<InspectionResponse>> InspectAsync(string indexName, InspectionRequest request, CancellationToken cancellationToken = default);

    /// <summary>Lists a page of a field's indexed terms.</summary>
    ValueTask<ServiceResult<TermsInspectionResponse>> InspectTermsAsync(string indexName, TermsInspectionRequest request, CancellationToken cancellationToken = default);

    /// <summary>Lists a page of the documents that contain a term.</summary>
    ValueTask<ServiceResult<PostingsInspectionResponse>> InspectPostingsAsync(string indexName, PostingsInspectionRequest request, CancellationToken cancellationToken = default);

    /// <summary>Shows how one document is stored.</summary>
    ValueTask<ServiceResult<DocumentInspectionResponse>> InspectDocumentAsync(string indexName, string documentId, CancellationToken cancellationToken = default);

    /// <summary>Describes the latest commit and its format health.</summary>
    ValueTask<ServiceResult<CommitInspectionResponse>> InspectCommitAsync(string indexName, CancellationToken cancellationToken = default);

    /// <summary>Lists engine statistics for every field, including vector graphs.</summary>
    ValueTask<ServiceResult<FieldStatisticsResponse>> InspectFieldStatisticsAsync(string indexName, CancellationToken cancellationToken = default);
}
