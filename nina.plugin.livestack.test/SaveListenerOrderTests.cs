using Moq;
using NINA.Core.Model;
using NINA.Core.Utility.WindowService;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Image.FileFormat;
using NINA.Image.Interfaces;
using NINA.Plugin.Livestack.Instructions;
using NINA.Plugin.Livestack.LivestackDockables;
using NINA.Plugin.Livestack.Utility;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.Mediator;

namespace nina.plugin.livestack.test {
    /// <summary>File name patterns of other plugins must reach live stacking no matter which plugin subscribed first.</summary>
    [NonParallelizable]
    [Apartment(ApartmentState.STA)]
    public class SaveListenerOrderTests {
        private const string SessionKey = "$$TSSESSIONID$$";

        [Test]
        public async Task ListenerIsCalledAfterListenersThatSubscribedLater() {
            await using CaptureTestContext host = new();
            ImageSaveMediatorX86 mediator = new(host.Profile.Object);
            List<string> calls = new();
            using LastBeforeSaveListener listener = new(mediator, (sender, e) => { calls.Add("livestack"); return Task.CompletedTask; });
            for (int i = 0; i < 2; i++) {
                string name = "other" + i;
                mediator.BeforeFinalizeImageSaved += (sender, e) => { calls.Add(name); return Task.CompletedTask; };
            }
            await RaiseAsync(mediator, host.Image().Object);
            await RaiseAsync(mediator, host.Image().Object);
            Assert.That(calls, Is.EqualTo(new[] { "other0", "other1", "livestack", "other0", "other1", "livestack" }));

            listener.Dispose();
            calls.Clear();
            await RaiseAsync(mediator, host.Image().Object);
            Assert.That(calls, Is.EqualTo(new[] { "other0", "other1" }));
        }

        [Test]
        public async Task LiveStackStartedFirstStillReceivesTheSessionIdentifier() {
            await using CaptureTestContext host = new();
            ImageSaveMediatorX86 mediator = new(host.Profile.Object);
            LivestackDockable dockable = new(host.Profile.Object, Mock.Of<IApplicationStatusMediator>(), mediator, host.Factory.Object,
                Mock.Of<IWindowServiceFactory>(), Mock.Of<ICameraMediator>(), host.Broker.Object);
            (Mock<IImageData> image, Task<IList<ImagePattern>> observed) = ObservedImage(host, "LIGHT");
            Task run = dockable.StartLiveStackCommand.ExecuteAsync(null);
            try {
                AddSessionProvider(mediator);
                await RaiseAsync(mediator, image.Object);
                AssertSession(await observed.WaitAsync(TimeSpan.FromSeconds(5)));
            } finally {
                await dockable.StopAsync();
                await run.WaitAsync(TimeSpan.FromSeconds(5));
                dockable.Dispose();
            }
        }

        [Test]
        public async Task FlatStackStartedFirstStillReceivesTheSessionIdentifier() {
            await using CaptureTestContext host = new();
            ImageSaveMediatorX86 mediator = new(host.Profile.Object);
            StackFlats instruction = new(host.Profile.Object, mediator, Mock.Of<IApplicationStatusMediator>());
            (Mock<IImageData> image, Task<IList<ImagePattern>> observed) = ObservedImage(host, "FLAT");
            instruction.SequenceBlockInitialize();
            try {
                AddSessionProvider(mediator);
                await RaiseAsync(mediator, image.Object);
                AssertSession(await observed.WaitAsync(TimeSpan.FromSeconds(5)));
            } finally {
                instruction.SequenceBlockTeardown();
            }
        }

        private static void AddSessionProvider(ImageSaveMediatorX86 mediator) {
            mediator.BeforeFinalizeImageSaved += (sender, e) => {
                e.AddImagePattern(new ImagePattern(SessionKey, "session") { Value = "0001" });
                return Task.CompletedTask;
            };
        }

        private static void AssertSession(IList<ImagePattern> patterns) {
            Assert.That(patterns.Select(p => (p.Key, p.Value)), Is.EqualTo(new[] { (SessionKey, "0001") }));
        }

        private static (Mock<IImageData>, Task<IList<ImagePattern>>) ObservedImage(CaptureTestContext host, string type) {
            TaskCompletionSource<IList<ImagePattern>> observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Mock<IImageData> image = host.Image(type);
            image.Setup(i => i.SaveToDisk(It.IsAny<FileSaveInfo>(), It.IsAny<CancellationToken>(), true, It.IsAny<IList<ImagePattern>>()))
                .Returns((FileSaveInfo info, CancellationToken token, bool force, IList<ImagePattern> patterns) => {
                    observed.TrySetResult(patterns);
                    return Task.FromException<string>(new IOException("Only the patterns matter here"));
                });
            return (image, observed.Task);
        }

        /// <summary>Raises both events in the order used by N.I.N.A.'s image save worker.</summary>
        private static async Task RaiseAsync(ImageSaveMediatorX86 mediator, IImageData image) {
            BeforeFinalizeImageSavedEventArgs e = CaptureTestContext.Event(image);
            await mediator.OnBeforeImageSaved(new BeforeImageSavedEventArgs(image, Task.FromResult(e.Image)));
            await mediator.OnBeforeFinalizeImageSaved(e);
        }
    }
}