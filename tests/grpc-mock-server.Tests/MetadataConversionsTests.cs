using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace GrpcMockServer.Tests;

public class MetadataConversionsTests
{
    [Fact]
    public void ToMetadata_MixedCaseKey_LowercasesKey()
    {
        var headers = new HeaderDictionary { { "X-Request-Id", "abc" } };

        var metadata = MetadataConversions.ToMetadata(headers);

        var entry = Assert.Single(metadata);
        Assert.Equal("x-request-id", entry.Key);
        Assert.Equal("abc", entry.Value);
    }

    [Fact]
    public void ToMetadata_MultiValueHeader_YieldsOneEntryPerValueInOrder()
    {
        var headers = new HeaderDictionary
        {
            { "x-tag", new StringValues(new[] { "first", "second", "third" }) }
        };

        var metadata = MetadataConversions.ToMetadata(headers);

        Assert.Equal(3, metadata.Count);
        Assert.All(metadata, e => Assert.Equal("x-tag", e.Key));
        Assert.Equal(new[] { "first", "second", "third" }, metadata.Select(e => e.Value));
    }

    [Fact]
    public void ToMetadata_PaddedBinaryHeader_DecodesToOriginalBytes()
    {
        byte[] expected = { 0x01, 0x02, 0x03, 0xFF };
        var headers = new HeaderDictionary { { "x-payload-bin", Convert.ToBase64String(expected) } };

        var metadata = MetadataConversions.ToMetadata(headers);

        var entry = Assert.Single(metadata);
        Assert.Equal("x-payload-bin", entry.Key);
        Assert.True(entry.IsBinary);
        Assert.Equal(expected, entry.ValueBytes);
    }

    [Theory]
    [InlineData(new byte[] { 0xFB })]             // base64 "+w==" -> length % 4 == 2 once unpadded
    [InlineData(new byte[] { 0x01, 0x02 })]       // base64 "AQI=" -> length % 4 == 3 once unpadded
    public void ToMetadata_UnpaddedBinaryHeader_DecodesToOriginalBytes(byte[] expected)
    {
        var unpadded = Convert.ToBase64String(expected).TrimEnd('=');
        Assert.NotEqual(0, unpadded.Length % 4);
        var headers = new HeaderDictionary { { "x-payload-bin", unpadded } };

        var metadata = MetadataConversions.ToMetadata(headers);

        var entry = Assert.Single(metadata);
        Assert.Equal(expected, entry.ValueBytes);
    }

    [Theory]
    [InlineData("A")]      // length % 4 == 1 can never be valid base64
    [InlineData("abcde")]  // length % 4 == 1 can never be valid base64
    [InlineData("@@@@")]   // not base64 characters
    [InlineData("AB=C")]   // padding in the middle
    public void ToMetadata_InvalidBinaryHeader_IsDroppedWithoutThrowing(string value)
    {
        var headers = new HeaderDictionary
        {
            { "x-payload-bin", value },
            { "x-plain", "kept" }
        };

        var metadata = MetadataConversions.ToMetadata(headers);

        var entry = Assert.Single(metadata);
        Assert.Equal("x-plain", entry.Key);
        Assert.Equal("kept", entry.Value);
    }

    [Fact]
    public void ToMetadata_NullValuesInStringValues_AreSkipped()
    {
        var headers = new HeaderDictionary
        {
            { "x-tag", new StringValues(new string[] { "a", null!, "b" }) }
        };

        var metadata = MetadataConversions.ToMetadata(headers);

        Assert.Equal(new[] { "a", "b" }, metadata.Select(e => e.Value));
    }

    [Fact]
    public void ToMetadata_EmptyDictionary_ReturnsEmptyMetadata()
    {
        var metadata = MetadataConversions.ToMetadata(new HeaderDictionary());

        Assert.Empty(metadata);
    }
}
