using Rowles.LeanCorpus.Document.Fields;

namespace Rowles.LeanCorpus.Tests.Core.Document;

/// <summary>
/// Contains unit tests for Field Validation.
/// </summary>
[Category(TestCategory.Unit)]
[Area(TestArea.Document)]
public sealed class FieldValidationTests
{
    /// <summary>
    /// Verifies the Fields: Reject Unsafe Field Names scenario.
    /// </summary>
    /// <param name="name">The name value for the test case.</param>
    [Theory(DisplayName = "Fields: Reject Unsafe Field Names")]
    [InlineData("")]
    [InlineData("bad\0name")]
    [InlineData("bad\u0001name")]
    [InlineData("bad\u001Fname")]
    [InlineData("bad\u007Fname")]
    [InlineData("bad\u0085name")]
    public void Fields_RejectUnsafeFieldNames(string name)
    {
        Assert.ThrowsAny<ArgumentException>(() => new TextField(name, "value"));
        Assert.ThrowsAny<ArgumentException>(() => new StringField(name, "value"));
        Assert.ThrowsAny<ArgumentException>(() => new NumericField(name, 1));
        Assert.ThrowsAny<ArgumentException>(() => new VectorField(name, new float[] { 1, 2 }));
        Assert.ThrowsAny<ArgumentException>(() => new GeoPointField(name, 51.5, -0.1));
        Assert.ThrowsAny<ArgumentException>(() => new BinaryField(name, new byte[] { 1, 2, 3 }));
    }

    /// <summary>
    /// Verifies the Vector Field: Rejects Empty And Non Finite Vectors scenario.
    /// </summary>
    [Fact(DisplayName = "Vector Field: Rejects Empty And Non Finite Vectors")]
    public void VectorField_RejectsEmptyAndNonFiniteVectors()
    {
        Assert.Throws<ArgumentException>(() => new VectorField("embedding", Array.Empty<float>()));
        Assert.Throws<ArgumentException>(() => new VectorField("embedding", new[] { 1f, float.NaN }));
        Assert.Throws<ArgumentException>(() => new VectorField("embedding", new[] { 1f, float.PositiveInfinity }));
        Assert.Throws<ArgumentException>(() => new VectorField("embedding", new[] { float.NegativeInfinity, 1f }));
        Assert.Equal([float.MaxValue, float.MinValue, -0f], new VectorField("embedding", new[] { float.MaxValue, float.MinValue, -0f }).Value.ToArray());
    }

    /// <summary>
    /// Verifies the Geo Point Field: Rejects Out Of Range Coordinates scenario.
    /// </summary>
    /// <param name="latitude">The latitude value for the test case.</param>
    /// <param name="longitude">The longitude value for the test case.</param>
    [Theory(DisplayName = "Geo Point Field: Rejects Out Of Range Coordinates")]
    [InlineData(-90.1, 0)]
    [InlineData(90.1, 0)]
    [InlineData(0, -180.1)]
    [InlineData(0, 180.1)]
    [InlineData(double.NaN, 0)]
    [InlineData(0, double.PositiveInfinity)]
    public void GeoPointField_RejectsOutOfRangeCoordinates(double latitude, double longitude)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GeoPointField("location", latitude, longitude));
    }

    [Theory(DisplayName = "Geo Point Field: Accepts The Poles And The Date Line")]
    [InlineData(-90, -180)]
    [InlineData(90, 180)]
    public void GeoPointField_AcceptsTheLimits(double latitude, double longitude)
    {
        var field = new GeoPointField("location", latitude, longitude);
        Assert.Equal((latitude, longitude), (field.Latitude, field.Longitude));
    }

    /// <summary>
    /// Verifies the Indexed Fields: Reject Invalid Boost Values scenario.
    /// </summary>
    [Theory(DisplayName = "Indexed Fields: Reject Invalid Boost Values")]
    [InlineData(0f)]
    [InlineData(-1f)]
    [InlineData(float.NaN)]
    [InlineData(float.PositiveInfinity)]
    [InlineData(float.NegativeInfinity)]
    [InlineData(-float.Epsilon)]
    public void IndexedFields_RejectInvalidBoostValues(float boost)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new TextField("body", "value", stored: true, boost));
        Assert.Throws<ArgumentOutOfRangeException>(() => new StringField("tag", "value", stored: true, boost));
        Assert.Throws<ArgumentOutOfRangeException>(() => new NumericField("price", 1, stored: true, boost));
        Assert.Throws<ArgumentOutOfRangeException>(() => new VectorField("embedding", new[] { 1f, 2f }, boost));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GeoPointField("location", 51.5, -0.1, boost));
    }
}
