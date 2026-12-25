using NINA.WPF.Base.Interfaces.Mediator;
using System;
using System.Threading.Tasks;

namespace NINA.Plugin.Livestack.Utility {
    /// <summary>
    /// Listens to BeforeFinalizeImageSaved behind every other listener.
    /// N.I.N.A. calls listeners in subscription order and other plugins add their file name patterns in that event,
    /// so a listener that reads the patterns has to be called after the ones that provide them. BeforeImageSaved is raised
    /// first for each image, which is used to move to the end of the list no matter who subscribed in the meantime.
    /// </summary>
    internal sealed class LastBeforeSaveListener : IDisposable {
        private readonly IImageSaveMediator imageSaveMediator;
        private readonly Func<object, BeforeFinalizeImageSavedEventArgs, Task> receive;
        private readonly object syncRoot = new();
        private bool disposed;

        internal LastBeforeSaveListener(IImageSaveMediator imageSaveMediator, Func<object, BeforeFinalizeImageSavedEventArgs, Task> receive) {
            this.imageSaveMediator = imageSaveMediator;
            this.receive = receive;
            imageSaveMediator.BeforeImageSaved += MoveToEnd;
            imageSaveMediator.BeforeFinalizeImageSaved += receive;
        }

        private Task MoveToEnd(object sender, BeforeImageSavedEventArgs e) {
            lock (syncRoot) {
                if (!disposed) {
                    imageSaveMediator.BeforeFinalizeImageSaved -= receive;
                    imageSaveMediator.BeforeFinalizeImageSaved += receive;
                }
            }
            return Task.CompletedTask;
        }

        public void Dispose() {
            lock (syncRoot) {
                if (disposed) { return; }
                disposed = true;
                imageSaveMediator.BeforeImageSaved -= MoveToEnd;
                imageSaveMediator.BeforeFinalizeImageSaved -= receive;
            }
        }
    }
}