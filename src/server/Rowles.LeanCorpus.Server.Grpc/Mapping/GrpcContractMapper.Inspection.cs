using System.Buffers;
using Google.Protobuf;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Common;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Documents;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Indexing;
using Rowles.LeanCorpus.Server.Abstractions.Contracts.Inspection;
using V1 = Rowles.LeanCorpus.Grpc.V1;

namespace Rowles.LeanCorpus.Server.Grpc;

internal static partial class GrpcContractMapper
{
    #region Document reads and delete by query

    internal static V1.FoundDocument ToGrpc(DocumentResponse document) => new()
    {
        DocumentId = document.DocumentId,
        Found = document.Found,
        DocumentJson = document.Document is { } json ? ByteString.CopyFromUtf8(json.GetRawText()) : ByteString.Empty,
    };

    internal static V1.MultiGetResponse ToGrpc(ResponseMetadata metadata, MultiGetResponse response)
    {
        V1.MultiGetResponse mapped = new() { Metadata = ToGrpc(metadata) };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        mapped.Documents.AddRange(response.Documents.Select(ToGrpc));
        return mapped;
    }

    internal static DeleteByQueryRequest ToContract(V1.DeleteByQueryRequest request) =>
        new(ToContract(request.Query), request.Refresh, ToContract(request.Durability));

    internal static V1.DeleteByQueryResponse ToGrpc(ResponseMetadata metadata, DeleteByQueryResponse response)
    {
        V1.DeleteByQueryResponse mapped = new() { Metadata = ToGrpc(metadata), Deleted = response.Deleted, Acknowledged = response.Acknowledged, WriteToken = ToGrpc(response.WriteToken) };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        return mapped;
    }

    #endregion

    #region Analysis and typed inspection

    internal static AnalyseRequest ToContract(V1.AnalyseRequest request) => new(
        request.Text,
        request.HasField ? request.Field : null,
        request.HasAnalyser ? request.Analyser : null,
        request.Definition is { } definition ? new AnalysisDefinition(definition.Tokeniser, definition.CharacterFilters.ToArray(), definition.TokenFilters.ToArray()) : null,
        request.IncludeStages);

    internal static V1.AnalyseResponse ToGrpc(ResponseMetadata metadata, AnalyseResponse response)
    {
        V1.AnalyseResponse mapped = new() { Metadata = ToGrpc(metadata), Analyser = response.Analyser, IsTruncated = response.IsTruncated };
        mapped.Tokens.AddRange(response.Tokens.Select(ToGrpc));
        foreach (AnalysisStage stage in response.Stages ?? [])
        {
            V1.AnalysisStage item = new() { Name = stage.Name };
            item.Tokens.AddRange(stage.Tokens.Select(ToGrpc));
            mapped.Stages.Add(item);
        }
        return mapped;
    }

    private static V1.AnalysedTerm ToGrpc(AnalysedTerm term) => new()
    {
        Term = term.Term,
        Position = term.Position,
        StartOffset = term.StartOffset,
        EndOffset = term.EndOffset,
        Type = term.Type,
        PositionLength = term.PositionLength,
    };

    internal static TermsInspectionRequest ToContract(V1.TermsInspectionRequest request) =>
        new(request.Field, request.HasPrefix ? request.Prefix : null, request.HasAfter ? request.After : null, request.Limit == 0 ? 100 : request.Limit);

    internal static V1.TermsInspectionResponse ToGrpc(ResponseMetadata metadata, TermsInspectionResponse response)
    {
        V1.TermsInspectionResponse mapped = new() { Metadata = ToGrpc(metadata), Field = response.Field };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        if (response.NextAfter is { } next)
            mapped.NextAfter = next;
        mapped.Terms.AddRange(response.Terms.Select(term => new V1.InspectedTerm { Term = term.Term, DocumentFrequency = term.DocumentFrequency, TotalTermFrequency = term.TotalTermFrequency }));
        return mapped;
    }

    internal static PostingsInspectionRequest ToContract(V1.PostingsInspectionRequest request) =>
        new(request.Field, request.Term, request.HasAfterDocument ? request.AfterDocument : null, request.Limit == 0 ? 100 : request.Limit, !request.ExcludePositions);

    internal static V1.PostingsInspectionResponse ToGrpc(ResponseMetadata metadata, PostingsInspectionResponse response)
    {
        V1.PostingsInspectionResponse mapped = new() { Metadata = ToGrpc(metadata), Field = response.Field, Term = response.Term };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        if (response.NextAfterDocument is { } next)
            mapped.NextAfterDocument = next;
        foreach (InspectedPosting posting in response.Postings)
        {
            V1.InspectedPosting item = new() { InternalDocumentId = posting.InternalDocumentId, SegmentId = posting.SegmentId, Frequency = posting.Frequency };
            if (posting.DocumentId is { } documentId)
                item.DocumentId = documentId;
            item.Positions.AddRange(posting.Positions ?? []);
            mapped.Postings.Add(item);
        }
        return mapped;
    }

    internal static V1.DocumentInspectionResponse ToGrpc(ResponseMetadata metadata, DocumentInspectionResponse response)
    {
        V1.DocumentInspectionResponse mapped = new()
        {
            Metadata = ToGrpc(metadata),
            DocumentId = response.DocumentId,
            InternalDocumentId = response.InternalDocumentId,
            SegmentId = response.SegmentId,
            IsTruncated = response.IsTruncated,
        };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        foreach ((string field, IReadOnlyList<string> values) in response.StoredFields)
        {
            V1.InspectedValues item = new();
            item.Values.AddRange(values);
            mapped.StoredFields[field] = item;
        }
        foreach (InspectedDocValue value in response.DocValues)
        {
            V1.InspectedDocValue item = new() { Field = value.Field, Kind = value.Kind };
            item.Values.AddRange(value.Values);
            mapped.DocValues.Add(item);
        }
        foreach ((string field, int dimension) in response.VectorDimensions)
            mapped.VectorDimensions[field] = dimension;
        return mapped;
    }

    internal static V1.CommitInspectionResponse ToGrpc(ResponseMetadata metadata, CommitInspectionResponse response)
    {
        V1.CommitInspectionResponse mapped = new()
        {
            Metadata = ToGrpc(metadata),
            DocumentCount = response.DocumentCount,
            LiveDocumentCount = response.LiveDocumentCount,
            DeletedDocumentCount = response.DeletedDocumentCount,
            FileCount = response.FileCount,
            TotalSizeBytes = response.TotalSizeBytes,
            HasUnsupportedFutureFormat = response.HasUnsupportedFutureFormat,
            HasOutdatedCodec = response.HasOutdatedCodec,
            HasUnknownFormat = response.HasUnknownFormat,
            OrphanFileCount = response.OrphanFileCount,
        };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        if (response.ContentToken is { } token)
            mapped.ContentToken = token;
        foreach (InspectedSegment segment in response.Segments)
        {
            V1.InspectedSegment item = new() { SegmentId = segment.SegmentId, SizeBytes = segment.SizeBytes };
            if (segment.DocumentCount is { } documents)
                item.DocumentCount = documents;
            if (segment.LiveDocumentCount is { } live)
                item.LiveDocumentCount = live;
            if (segment.CommitGeneration is { } segmentGeneration)
                item.CommitGeneration = segmentGeneration;
            if (segment.DeleteGeneration is { } deleteGeneration)
                item.DeleteGeneration = deleteGeneration;
            if (segment.IsCompound is { } compound)
                item.IsCompound = compound;
            foreach (InspectedFile file in segment.Files)
            {
                V1.InspectedFile mappedFile = new() { FileName = file.FileName, CodecName = file.CodecName };
                if (file.FormatVersion is { } version)
                    mappedFile.FormatVersion = version;
                if (file.CurrentFormatVersion is { } current)
                    mappedFile.CurrentFormatVersion = current;
                item.Files.Add(mappedFile);
            }
            item.Warnings.AddRange(segment.Warnings);
            mapped.Segments.Add(item);
        }
        foreach (InspectedIssue issue in response.Issues)
        {
            V1.InspectedIssue item = new() { Severity = issue.Severity, Code = issue.Code, Message = issue.Message };
            if (issue.FileName is { } fileName)
                item.FileName = fileName;
            mapped.Issues.Add(item);
        }
        return mapped;
    }

    internal static V1.FieldStatisticsResponse ToGrpc(ResponseMetadata metadata, FieldStatisticsResponse response)
    {
        V1.FieldStatisticsResponse mapped = new() { Metadata = ToGrpc(metadata) };
        if (response.CommitGeneration is { } generation)
            mapped.CommitGeneration = generation;
        foreach (InspectedField field in response.Fields)
        {
            V1.InspectedField item = new()
            {
                Name = field.Name,
                Indexed = field.Indexed,
                Stored = field.Stored,
                HasDocValues = field.HasDocValues,
                HasTermVectors = field.HasTermVectors,
                DocumentCount = field.DocumentCount,
            };
            if (field.SchemaType is { } schemaType)
                item.SchemaType = schemaType;
            if (field.UniqueTermCount is { } unique)
                item.UniqueTermCount = unique;
            if (field.TotalTermFrequency is { } total)
                item.TotalTermFrequency = total;
            if (field.VectorDimension is { } dimension)
                item.VectorDimension = dimension;
            if (field.VectorQuantisation is { } quantisation)
                item.VectorQuantisation = quantisation;
            if (field.HasVectorGraph is { } graph)
                item.HasVectorGraph = graph;
            if (field.VectorGraphNodeCount is { } nodes)
                item.VectorGraphNodeCount = nodes;
            if (field.SpatialKind is { } spatial)
                item.SpatialKind = spatial;
            mapped.Fields.Add(item);
        }
        return mapped;
    }

    #endregion
}
