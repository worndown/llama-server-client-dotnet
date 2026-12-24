using LLamaServerClient;
using LLamaServerClient.Embeddings;

namespace UnitTests;

[TestClass]
public sealed class EmbeddingContractTests
{
    [TestMethod]
    public void RequestsRejectNullEmptyAndNullContents()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => new EmbeddingRequest(null!));
        Assert.ThrowsExactly<ArgumentException>(() => new EmbeddingRequest([]));
        Assert.ThrowsExactly<ArgumentException>(() => new EmbeddingRequest([null!]));
        Assert.ThrowsExactly<ArgumentException>(() => new EmbeddingRequest([EmbeddingContent.Text("valid"), null!]));
    }

    [TestMethod]
    public void RequestsSnapshotContentsOnceInInputOrder()
    {
        EmbeddingContent first = EmbeddingContent.Text("first");
        EmbeddingContent second = EmbeddingContent.Text("second");
        List<EmbeddingContent> source = [first, second];
        int enumerations = 0;

        IEnumerable<EmbeddingContent> Contents()
        {
            enumerations++;
            foreach (EmbeddingContent content in source)
            {
                yield return content;
            }
        }

        EmbeddingRequest request = new(Contents());
        source[0] = EmbeddingContent.Text("changed");
        source.Clear();

        Assert.AreEqual(1, enumerations);
        CollectionAssert.AreEqual(new[] { first, second }, request.Contents.ToArray());
        IList<EmbeddingContent> snapshot = (IList<EmbeddingContent>)request.Contents;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot[0] = second);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Add(first));
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(-1)]
    [DataRow(0)]
    [DataRow(1)]
    [DataRow(2)]
    [DataRow(3)]
    [DataRow(int.MaxValue)]
    public void RequestsAcceptSupportedNormalizationValues(int? normalization)
    {
        EmbeddingRequest request = new([EmbeddingContent.Text("text")]) { Normalization = normalization };
        Assert.AreEqual(normalization, request.Normalization);
    }

    [TestMethod]
    public void RequestsLeaveNormalizationUnspecifiedByDefault()
    {
        Assert.IsNull(new EmbeddingRequest([EmbeddingContent.Text("text")]).Normalization);
    }

    [TestMethod]
    [DataRow(-2)]
    [DataRow(int.MinValue)]
    public void RequestsRejectNormalizationBelowMinusOne(int normalization)
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() =>
            new EmbeddingRequest([EmbeddingContent.Text("text")]) { Normalization = normalization });
    }

    [TestMethod]
    [DataRow(" ")]
    [DataRow("\t\r\n")]
    [DataRow("  café 🌍\r\n ")]
    [DataRow("a\0b")]
    public void TextContentPreservesSuppliedTextExactly(string text)
    {
        EmbeddingContent content = EmbeddingContent.Text(text);

        Assert.AreEqual(text, content.TextValue);
        Assert.AreEqual(1, content.Parts.Count);
        Assert.IsInstanceOfType<EmbeddingPart.TextPart>(content.Parts[0]);
        Assert.AreEqual(text, ((EmbeddingPart.TextPart)content.Parts[0]).Value);
    }

    [TestMethod]
    [DataRow("first", "second", "firstsecond")]
    [DataRow(" first ", "\tsecond\r\n", " first \tsecond\r\n")]
    [DataRow("", " ", " ")]
    public void TextOnlyPartsConcatenateWithoutSeparators(string first, string second, string expected)
    {
        EmbeddingContent content = EmbeddingContent.FromParts(
            EmbeddingPart.Text(first), EmbeddingPart.Text(""), EmbeddingPart.Text(second));

        Assert.AreEqual(expected, content.TextValue);
        Assert.AreEqual(3, content.Parts.Count);
    }

    [TestMethod]
    public void TextFactoriesRejectNullAndEmptyTextOnlyContent()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => EmbeddingPart.Text(null!));
        Assert.ThrowsExactly<ArgumentNullException>(() => EmbeddingContent.Text(null!));
        Assert.ThrowsExactly<ArgumentException>(() => EmbeddingContent.Text(""));
        Assert.ThrowsExactly<ArgumentException>(() => EmbeddingContent.FromParts(EmbeddingPart.Text("")));
        Assert.ThrowsExactly<ArgumentException>(() =>
            EmbeddingContent.FromParts(EmbeddingPart.Text(""), EmbeddingPart.Text("")));
    }

    [TestMethod]
    public void ContentRejectsNullEmptyAndNullParts()
    {
        Assert.ThrowsExactly<ArgumentNullException>(() => EmbeddingContent.FromParts(null!));
        Assert.ThrowsExactly<ArgumentException>(() => EmbeddingContent.FromParts());
        Assert.ThrowsExactly<ArgumentException>(() => EmbeddingContent.FromParts([null!]));
        Assert.ThrowsExactly<ArgumentException>(() =>
            EmbeddingContent.FromParts(EmbeddingPart.Text("valid"), null!));
        Assert.ThrowsExactly<ArgumentException>(() =>
            EmbeddingContent.FromParts(EmbeddingPart.Image(new byte[] { 1 }), null!));
    }

    [TestMethod]
    public void ContentSnapshotsPartsInSuppliedOrder()
    {
        EmbeddingPart text = EmbeddingPart.Text("before");
        EmbeddingPart image = EmbeddingPart.Image(new byte[] { 1 });
        EmbeddingPart audio = EmbeddingPart.Audio(new byte[] { 2 });
        EmbeddingPart video = EmbeddingPart.Video(new byte[] { 3 });
        EmbeddingPart trailing = EmbeddingPart.Text("after");
        EmbeddingPart[] source = [text, image, audio, video, trailing];

        EmbeddingContent content = EmbeddingContent.FromParts(source);
        Array.Fill(source, EmbeddingPart.Text("changed"));

        CollectionAssert.AreEqual(new[] { text, image, audio, video, trailing }, content.Parts.ToArray());
        Assert.IsNull(content.TextValue);
        IList<EmbeddingPart> snapshot = (IList<EmbeddingPart>)content.Parts;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot[0] = image);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Clear());
    }

    [TestMethod]
    [DataRow(ModelModalities.Image)]
    [DataRow(ModelModalities.Audio)]
    [DataRow(ModelModalities.Video)]
    public void ContentAcceptsMediaOnlyAndMixedPartsWithEmptyText(ModelModalities modality)
    {
        EmbeddingPart media = Media(modality, new byte[] { 1, 2, 3 });
        EmbeddingContent mediaOnly = EmbeddingContent.FromParts(media);
        EmbeddingContent mixed = EmbeddingContent.FromParts(EmbeddingPart.Text(""), media, EmbeddingPart.Text(""));

        Assert.AreSame(media, mediaOnly.Parts[0]);
        Assert.AreSame(media, mixed.Parts[1]);
        Assert.IsNull(mediaOnly.TextValue);
        Assert.IsNull(mixed.TextValue);
    }

    [TestMethod]
    [DataRow(ModelModalities.Image)]
    [DataRow(ModelModalities.Audio)]
    [DataRow(ModelModalities.Video)]
    public void MediaFactoriesSnapshotOnlyTheSuppliedMemorySlice(ModelModalities modality)
    {
        byte[] source = [99, 1, 2, 3, 99];
        EmbeddingPart part = Media(modality, source.AsMemory(1, 3));
        Array.Fill(source, (byte)0);

        Assert.IsInstanceOfType<EmbeddingPart.MediaPart>(part);
        EmbeddingPart.MediaPart media = (EmbeddingPart.MediaPart)part;
        Assert.AreEqual(modality, media.Modality);
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, media.Data.ToArray());
    }

    [TestMethod]
    [DataRow(ModelModalities.Image)]
    [DataRow(ModelModalities.Audio)]
    [DataRow(ModelModalities.Video)]
    public void MediaFactoriesRejectEmptyPayloads(ModelModalities modality)
    {
        Assert.ThrowsExactly<ArgumentException>(() => Media(modality, ReadOnlyMemory<byte>.Empty));
        Assert.ThrowsExactly<ArgumentException>(() => Media(modality, default));
        Assert.ThrowsExactly<ArgumentException>(() => Media(modality, new byte[] { 1 }.AsMemory(0, 0)));
    }

    [TestMethod]
    [DataRow(1)]
    [DataRow(3)]
    public void ResultsSnapshotAllPooledOrPerTokenVectors(int vectorCount)
    {
        float[] source = [99, -0.0f, float.Epsilon, -2.5f, 99];
        List<ReadOnlyMemory<float>> vectors = Enumerable.Repeat<ReadOnlyMemory<float>>(source.AsMemory(1, 3), vectorCount).ToList();
        int[] expectedBits = source.AsSpan(1, 3).ToArray().Select(BitConverter.SingleToInt32Bits).ToArray();

        EmbeddingResult result = new(4, vectors);
        Array.Fill(source, 0.5f);
        vectors.Clear();

        Assert.AreEqual(4, result.Index);
        Assert.AreEqual(vectorCount, result.Vectors.Count);
        foreach (ReadOnlyMemory<float> vector in result.Vectors)
        {
            CollectionAssert.AreEqual(expectedBits, vector.ToArray().Select(BitConverter.SingleToInt32Bits).ToArray());
        }

        IList<ReadOnlyMemory<float>> snapshot = (IList<ReadOnlyMemory<float>>)result.Vectors;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot[0] = ReadOnlyMemory<float>.Empty);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Clear());
    }

    [TestMethod]
    public void ResponsesSnapshotResultsInInputIndexOrder()
    {
        EmbeddingResult first = new(0, new ReadOnlyMemory<float>[] { new float[] { 1, 2 } });
        EmbeddingResult second = new(1, new ReadOnlyMemory<float>[] { new float[] { 3, 4 } });
        List<EmbeddingResult> source = [second, first];

        EmbeddingResponse response = new(source);
        source.Clear();

        CollectionAssert.AreEqual(new[] { first, second }, response.Results.ToArray());
        IList<EmbeddingResult> snapshot = (IList<EmbeddingResult>)response.Results;
        Assert.IsTrue(snapshot.IsReadOnly);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot[0] = second);
        Assert.ThrowsExactly<NotSupportedException>(() => snapshot.Clear());
    }

    private static EmbeddingPart Media(ModelModalities modality, ReadOnlyMemory<byte> data) => modality switch
    {
        ModelModalities.Image => EmbeddingPart.Image(data),
        ModelModalities.Audio => EmbeddingPart.Audio(data),
        ModelModalities.Video => EmbeddingPart.Video(data),
        _ => throw new AssertFailedException("Unsupported test modality.")
    };
}