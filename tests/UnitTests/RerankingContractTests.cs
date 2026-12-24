using System.Reflection;
using LLamaServerClient.Reranking;
using LLamaServerClient.Transport;

namespace UnitTests;

[TestClass]
public sealed class RerankingContractTests
{
    [TestMethod]
    public void RequestsRejectNullQueryAndNullEmptyOrNullDocuments()
    {
        RerankingContent query = RerankingContent.Text("query");
        RerankingContent document = RerankingContent.Text("document");

        Assert.ThrowsExactly<ArgumentNullException>(() => new RerankingRequest(null!, [document]));
        Assert.ThrowsExactly<ArgumentNullException>(() => new RerankingRequest(query, null!));
        Assert.ThrowsExactly<ArgumentException>(() => new RerankingRequest(query, []));
        Assert.ThrowsExactly<ArgumentException>(() => new RerankingRequest(query, [null!]));
        Assert.ThrowsExactly<ArgumentException>(() => new RerankingRequest(query, [document, null!]));
        Assert.ThrowsExactly<ArgumentException>(() => new RerankingRequest(query, [null!, document]));
    }

    [TestMethod]
    public void RequestsSnapshotDocumentsOnceInInputOrder()
    {
        RerankingContent query = RerankingContent.Image(new byte[] { 1 }, "query");
        RerankingContent first = RerankingContent.Text("first");
        RerankingContent second = RerankingContent.Image(new byte[] { 2 }, "second");
        List<RerankingContent> source = [first, second];
        int enumerations = 0;

        IEnumerable<RerankingContent> Documents()
        {
            enumerations++;
            foreach (RerankingContent document in source)
            {
                yield return document;
            }
        }

        RerankingRequest request = new(query, Documents());
        source[0] = RerankingContent.Text("changed");
        source.Clear();

        Assert.AreEqual(1, enumerations);
        Assert.AreSame(query, request.Query);
        CollectionAssert.AreEqual(new[] { first, second }, request.Documents.ToArray());
        IList<RerankingContent> snapshot = (IList<RerankingContent>)request.Documents;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot[0] = second);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Add(first));
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Clear());
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(int.MaxValue)]
    public void RequestsAcceptNonnegativeAndUnspecifiedTopN(int? topN)
    {
        RerankingRequest request = new(RerankingContent.Text("query"), [RerankingContent.Text("document")]) { TopN = topN };

        Assert.AreEqual(topN, request.TopN);
        Assert.AreEqual(1, request.Documents.Count);
    }

    [TestMethod]
    public void RequestsLeaveTopNUnspecifiedByDefault()
    {
        Assert.IsNull(new RerankingRequest(RerankingContent.Text("query"), [RerankingContent.Text("document")]).TopN);
    }

    [TestMethod]
    [DataRow(-1)]
    [DataRow(-2)]
    [DataRow(int.MinValue)]
    public void RequestsRejectNegativeTopN(int topN)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new RerankingRequest(RerankingContent.Text("query"), [RerankingContent.Text("document")]) { TopN = topN });
    }

    [TestMethod]
    [DataRow(" ")]
    [DataRow("\t\r\n")]
    [DataRow("  café 🌍\r\n ")]
    [DataRow("a\0b")]
    public void TextContentPreservesSuppliedTextExactly(string text)
    {
        RerankingContent content = RerankingContent.Text(text);

        Assert.AreEqual(text, content.TextValue);
        Assert.AreEqual(0, content.Images.Count);
        IList<ReadOnlyMemory<byte>> snapshot = (IList<ReadOnlyMemory<byte>>)content.Images;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Add(new byte[] { 1 }));
    }

    [TestMethod]
    public void TextFactoryRejectsNullAndEmptyText()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => RerankingContent.Text(null!));
        Assert.ThrowsExactly<ArgumentException>(() => RerankingContent.Text(""));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow(" ")]
    [DataRow("\t\r\n")]
    [DataRow("  café 🌍\r\n ")]
    [DataRow("a\0b")]
    public void ImageFactoriesPreserveOptionalTextExactly(string? text)
    {
        byte[] image = [1, 2, 3];
        RerankingContent single = RerankingContent.Image(image, text);
        RerankingContent multiple = RerankingContent.FromImages([image], text);

        Assert.AreEqual(text, single.TextValue);
        Assert.AreEqual(text, multiple.TextValue);
        Assert.AreEqual(1, single.Images.Count);
        Assert.AreEqual(1, multiple.Images.Count);
        CollectionAssert.AreEqual(image, single.Images[0].ToArray());
        CollectionAssert.AreEqual(image, multiple.Images[0].ToArray());
    }

    [TestMethod]
    public void ImageFactoriesLeaveTextAbsentByDefault()
    {
        Assert.IsNull(RerankingContent.Image(new byte[] { 1 }).TextValue);
        Assert.IsNull(RerankingContent.FromImages([new byte[] { 1 }]).TextValue);
    }

    [TestMethod]
    public void ImageFactorySnapshotsOnlyTheSuppliedMemorySlice()
    {
        byte[] source = [99, 1, 2, 3, 99];
        RerankingContent content = RerankingContent.Image(source.AsMemory(1, 3));
        Array.Fill(source, (byte)0);

        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, content.Images[0].ToArray());
        IList<ReadOnlyMemory<byte>> snapshot = (IList<ReadOnlyMemory<byte>>)content.Images;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot[0] = ReadOnlyMemory<byte>.Empty);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Clear());
    }

    [TestMethod]
    public void MultipleImagesSnapshotCollectionOnceAndCopyOnlySuppliedMemorySlices()
    {
        byte[] first = [99, 1, 2, 3, 99];
        byte[] second = [99, 4, 5, 99];
        List<ReadOnlyMemory<byte>> source = [first.AsMemory(1, 3), second.AsMemory(1, 2)];
        int enumerations = 0;

        IEnumerable<ReadOnlyMemory<byte>> Images()
        {
            enumerations++;
            foreach (ReadOnlyMemory<byte> image in source)
            {
                yield return image;
            }
        }

        RerankingContent content = RerankingContent.FromImages(Images());
        Array.Fill(first, (byte)0);
        Array.Fill(second, (byte)0);
        source[0] = new byte[] { 9 };
        source.Clear();

        Assert.AreEqual(1, enumerations);
        Assert.AreEqual(2, content.Images.Count);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, content.Images[0].ToArray());
        CollectionAssert.AreEqual(new byte[] { 4, 5 }, content.Images[1].ToArray());
        IList<ReadOnlyMemory<byte>> snapshot = (IList<ReadOnlyMemory<byte>>)content.Images;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot[0] = ReadOnlyMemory<byte>.Empty);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Add(new byte[] { 6 }));
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Clear());
    }

    [TestMethod]
    public void ImageFactoriesRejectEmptyPayloads()
    {
        ReadOnlyMemory<byte>[] emptyPayloads = [ReadOnlyMemory<byte>.Empty, default, new byte[] { 1 }.AsMemory(0, 0)];
        foreach (ReadOnlyMemory<byte> empty in emptyPayloads)
        {
            Assert.ThrowsExactly<ArgumentException>(() => RerankingContent.Image(empty));
            Assert.ThrowsExactly<ArgumentException>(() => RerankingContent.Image(empty, "text"));
            Assert.ThrowsExactly<ArgumentException>(() => RerankingContent.FromImages([empty]));
            Assert.ThrowsExactly<ArgumentException>(() => RerankingContent.FromImages([new byte[] { 1 }, empty], "text"));
            Assert.ThrowsExactly<ArgumentException>(() => RerankingContent.FromImages([empty, new byte[] { 1 }]));
        }
    }

    [TestMethod]
    public void MultipleImagesRejectNullAndEmptyCollections()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => RerankingContent.FromImages(null!));
        Assert.ThrowsExactly<ArgumentException>(() => RerankingContent.FromImages([]));
        Assert.ThrowsExactly<ArgumentException>(() => RerankingContent.FromImages([], "text"));
    }

    [TestMethod]
    [DataRow(-2.5)]
    [DataRow(0.95)]
    [DataRow(1.5)]
    [DataRow(double.Epsilon)]
    [DataRow(double.MaxValue)]
    [DataRow(double.MinValue)]
    [DataRow(-0.0)]
    public void ResultsPreserveOriginalIndexAndExactScore(double relevanceScore)
    {
        RerankingResult result = new(4, relevanceScore);

        Assert.AreEqual(4, result.Index);
        Assert.AreEqual(BitConverter.DoubleToInt64Bits(relevanceScore), BitConverter.DoubleToInt64Bits(result.RelevanceScore));
    }

    [TestMethod]
    [DataRow(0, 0)]
    [DataRow(7, 12)]
    [DataRow(12, 7)]
    [DataRow(int.MaxValue, int.MaxValue)]
    public void UsagePreservesBothTokenCounts(int promptTokens, int totalTokens)
    {
        RerankingUsage usage = new(promptTokens, totalTokens);

        Assert.AreEqual(promptTokens, usage.PromptTokens);
        Assert.AreEqual(totalTokens, usage.TotalTokens);
    }

    [TestMethod]
    public void ResponsesSnapshotResultsOnceInServerRankingOrderIncludingTies()
    {
        RerankingResult first = new(2, 1.5);
        RerankingResult tied = new(0, 1.5);
        RerankingResult last = new(1, -2.5);
        RerankingUsage usage = new(7, 12);
        List<RerankingResult> source = [first, tied, last];
        int enumerations = 0;

        IEnumerable<RerankingResult> Results()
        {
            enumerations++;
            foreach (RerankingResult result in source)
            {
                yield return result;
            }
        }

        RerankingResponse response = new("org/model&model=other#fragment+%2F", usage, Results());
        source[0] = last;
        source.Clear();

        Assert.AreEqual(1, enumerations);
        Assert.AreEqual("org/model&model=other#fragment+%2F", response.Model);
        Assert.AreSame(usage, response.Usage);
        CollectionAssert.AreEqual(new[] { first, tied, last }, response.Results.ToArray());
        IList<RerankingResult> snapshot = (IList<RerankingResult>)response.Results;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot[0] = last);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Add(first));
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Clear());
    }

    [TestMethod]
    public void ResponsesAcceptEmptyResultsWithNonzeroUsage()
    {
        RerankingResponse response = new("model", new RerankingUsage(7, 12), []);

        Assert.AreEqual(0, response.Results.Count);
        Assert.AreEqual(7, response.Usage.PromptTokens);
        Assert.AreEqual(12, response.Usage.TotalTokens);
    }

    [TestMethod]
    public void ResponseTypesHaveNoPublicConstructorsOrWritableProperties()
    {
        Type[] types = [typeof(RerankingResult), typeof(RerankingUsage), typeof(RerankingResponse)];
        foreach (Type type in types)
        {
            Assert.IsTrue(type.IsSealed);
            Assert.AreEqual(0, type.GetConstructors().Length);
            foreach (PropertyInfo property in type.GetProperties())
            {
                Assert.IsNull(property.SetMethod);
            }
        }
    }

    [TestMethod]
    public void ModelOverloadsRejectInvalidInputs()
    {
        using RestClient client = new(new Uri("http://localhost/"), null);
        RerankerModel model = new("model", client);

        Assert.ThrowsExactly<ArgumentNullException>(() => model.RerankAsync((RerankingRequest)null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => model.RerankAsync(null!, "document"));
        Assert.ThrowsExactly<ArgumentNullException>(() => model.RerankAsync("query", (string)null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => model.RerankAsync(null!, new[] { "document" }));
        Assert.ThrowsExactly<ArgumentNullException>(() => model.RerankAsync("query", (IEnumerable<string>)null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => model.RerankAsync("query", new[] { "document", null! }));
        Assert.ThrowsExactly<ArgumentException>(() => model.RerankAsync("", "document"));
        Assert.ThrowsExactly<ArgumentException>(() => model.RerankAsync("query", ""));
        Assert.ThrowsExactly<ArgumentException>(() => model.RerankAsync("", new[] { "document" }));
        Assert.ThrowsExactly<ArgumentException>(() => model.RerankAsync("query", Array.Empty<string>()));
        Assert.ThrowsExactly<ArgumentException>(() => model.RerankAsync("query", new[] { "document", "" }));
    }
}