// The "legacy" build also runs in browsers that are a few versions behind.
import { getDocument, GlobalWorkerOptions, PDFDataRangeTransport } from "pdfjs-dist/legacy/build/pdf.mjs";
import worker from "pdfjs-dist/legacy/build/pdf.worker.min.mjs?url";
import { extraPart, type ExtraFile } from "./api";

GlobalWorkerOptions.workerSrc = worker;

/** Loads only the parts that are shown, because an artbook can have 1 GB. */
class Parts extends PDFDataRangeTransport {
  constructor(
    private id: string,
    private file: ExtraFile,
    private onError: (e: unknown) => void,
  ) {
    super(file.size, null);
  }
  override async requestDataRange(begin: number, end: number) {
    try {
      this.onDataRange(begin, new Uint8Array(await extraPart(this.id, this.file, begin, end)));
    } catch (e) {
      this.onError(e);
    }
  }
}

/** `onError` hears about parts that could not be loaded, which the returned task does not. */
export const openPdf = (id: string, file: ExtraFile, onError: (e: unknown) => void) =>
  getDocument({
    range: new Parts(id, file, onError),
    disableAutoFetch: true,
    disableStream: true,
    rangeChunkSize: 1 << 20,
    cMapUrl: "/pdf/cmaps/",
    iccUrl: "/pdf/iccs/",
    standardFontDataUrl: "/pdf/standard_fonts/",
    wasmUrl: "/pdf/wasm/",
  });

let queue: Promise<unknown> = Promise.resolve();

/** Draws the first page. One after the other, because each needs a lot of memory for a moment. */
export function drawCover(id: string, file: ExtraFile, canvas: HTMLCanvasElement, width: number): Promise<void> {
  const drawn = queue.then(async () => {
    // Left the page meanwhile.
    if (!canvas.isConnected) return;
    let lost: (e: unknown) => void;
    const loss = new Promise<never>((_, reject) => (lost = reject));
    const loading = openPdf(id, file, (e) => lost(e));
    try {
      const page = await Promise.race([loading.promise.then((pdf) => pdf.getPage(1)), loss]);
      const viewport = page.getViewport({ scale: width / page.getViewport({ scale: 1 }).width });
      canvas.width = viewport.width;
      canvas.height = viewport.height;
      await Promise.race([page.render({ canvas, viewport }).promise, loss]);
    } finally {
      loading.destroy();
    }
  });
  queue = drawn.catch(() => {});
  return drawn;
}
