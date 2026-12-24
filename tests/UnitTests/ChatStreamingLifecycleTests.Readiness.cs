using LLamaServerClient;
using LLamaServerClient.DTO;

namespace UnitTests;

public sealed partial class ChatStreamingLifecycleTests
{
    [TestMethod]
    [DataRow(ModelStatus.Unknown)]
    [DataRow(ModelStatus.Unloaded)]
    [DataRow(ModelStatus.Loading)]
    [DataRow(ModelStatus.Downloading)]
    [DataRow(ModelStatus.Incomplete)]
    [DataRow(ModelStatus.Loaded)]
    [DataRow(ModelStatus.Sleeping)]
    public async Task StreamRequiresCurrentResidentPropertiesAndReleasesGateOnReadinessFailure(ModelStatus status)
    {
        using Context context = new();
        ControlledEnumerable source = new();
        IAsyncEnumerable<int> stream = context.Stream(source);
        context.Model.SetModelStatus(ModelStatus.Unloaded);
        context.Model.SetModelStatus(status);
        await using IAsyncEnumerator<int> enumerator = stream.GetAsyncEnumerator();
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        StringAssert.Contains(error.Message, context.Model.Id);
        Assert.AreEqual(0, source.FactoryCount);
        context.Model.InitializeModelProperties(new ModelPropsDto());
        await context.RequestAsync().WaitAsync(Watchdog);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueuedStreamChecksReadinessAndCapturesPropertiesAfterLifecycleCompletion(bool load)
    {
        using Context context = new();
        ControlledEnumerable source = new();
        IAsyncEnumerable<int> stream = context.Stream(source);
        if (load)
        {
            context.Model.SetModelStatus(ModelStatus.Unloaded);
        }

        TaskCompletionSource started = NewSignal();
        context.Respond = (_, _) =>
        {
            started.SetResult();
            return Task.FromResult(Json("{\"success\":true}"));
        };
        Task lifecycle = load ? context.Model.LoadAsync() : context.Model.UnloadAsync();
        await started.Task.WaitAsync(Watchdog);
        await using IAsyncEnumerator<int> enumerator = stream.GetAsyncEnumerator();
        Task<bool> move = enumerator.MoveNextAsync().AsTask();
        Assert.IsFalse(move.IsCompleted);
        Assert.AreEqual(0, source.FactoryCount);
        if (load)
        {
            context.Model.InitializeModelProperties(new ModelPropsDto
            {
                IsSleeping = true, MediaMarker = "[updated]",
                Modalities = new ModalitiesDto { Vision = true, Audio = true, Video = true }
            });
        }
        else
        {
            context.Model.SetModelStatus(ModelStatus.Unloaded);
        }

        await lifecycle.WaitAsync(Watchdog);
        if (load)
        {
            Assert.IsTrue(await move.WaitAsync(Watchdog));
            Assert.AreEqual(ModelStatus.Sleeping, context.Model.Status);
            Assert.AreEqual(ModelModalities.Text | ModelModalities.Image | ModelModalities.Audio | ModelModalities.Video, source.Modalities);
            Assert.AreEqual("[updated]", source.MediaMarker);
            Assert.IsFalse(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
            Assert.AreEqual(ModelStatus.Sleeping, context.Model.Status);
        }
        else
        {
            await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => move.WaitAsync(Watchdog));
            Assert.AreEqual(0, source.FactoryCount);
            context.Model.InitializeModelProperties(new ModelPropsDto());
        }

        await context.RequestAsync().WaitAsync(Watchdog);
    }

    [TestMethod]
    public async Task StreamUsesPropertiesAtAcquisitionAndRetainsItsCapturedValues()
    {
        using Context context = new();
        ControlledEnumerable source = new();
        IAsyncEnumerable<int> stream = context.Stream(source);
        context.Model.InitializeModelProperties(new ModelPropsDto
        {
            IsSleeping = true, MediaMarker = "[before]", Modalities = new ModalitiesDto { Vision = true }
        });
        await using IAsyncEnumerator<int> enumerator = stream.GetAsyncEnumerator();
        Assert.IsTrue(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        context.Model.InitializeModelProperties(new ModelPropsDto { MediaMarker = "[after]" });
        Assert.IsFalse(await enumerator.MoveNextAsync().AsTask().WaitAsync(Watchdog));
        Assert.AreEqual(ModelModalities.Text | ModelModalities.Image, source.Modalities);
        Assert.AreEqual("[before]", source.MediaMarker);
        Assert.AreEqual(1, source.FactoryCount);
    }
}