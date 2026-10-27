import type { FrameMsg } from "@hm/protocol";

interface Feed {
  canvas: HTMLCanvasElement;
  ctx: CanvasRenderingContext2D;
  busy: boolean;
  hasFrame: boolean;
}

const MAX_DPR = 1.5;

function fit(
  ctx: CanvasRenderingContext2D,
  image: CanvasImageSource,
  sourceWidth: number,
  sourceHeight: number,
): void {
  const width = ctx.canvas.width;
  const height = ctx.canvas.height;
  ctx.fillStyle = "#05070c";
  ctx.fillRect(0, 0, width, height);

  if (sourceWidth <= 0 || sourceHeight <= 0) return;

  const scale = Math.min(width / sourceWidth, height / sourceHeight);
  const drawWidth = sourceWidth * scale;
  const drawHeight = sourceHeight * scale;
  ctx.drawImage(
    image,
    (width - drawWidth) / 2,
    (height - drawHeight) / 2,
    drawWidth,
    drawHeight,
  );
}

export class StreamView {
  private readonly ghost: Feed;
  private readonly player: Feed;
  private readonly observer: ResizeObserver;
  private readonly onGhostFrame: (() => void) | null;

  constructor(
    ghostCanvas: HTMLCanvasElement,
    playerCanvas: HTMLCanvasElement,
    onGhostFrame: (() => void) | null = null,
  ) {
    this.ghost = this.makeFeed(ghostCanvas);
    this.player = this.makeFeed(playerCanvas);
    this.onGhostFrame = onGhostFrame;

    this.observer = new ResizeObserver(() => this.resize());
    this.observer.observe(ghostCanvas);
    this.observer.observe(playerCanvas);
    this.resize();
  }

  private makeFeed(canvas: HTMLCanvasElement): Feed {
    const ctx = canvas.getContext("2d", { alpha: false });
    if (!ctx) throw new Error("Canvas 2D context is unavailable");
    return { canvas, ctx, busy: false, hasFrame: false };
  }

  private resize(): void {
    const dpr = Math.min(MAX_DPR, window.devicePixelRatio || 1);
    for (const feed of [this.ghost, this.player]) {
      const rect = feed.canvas.getBoundingClientRect();
      const width = Math.max(1, Math.round(rect.width * dpr));
      const height = Math.max(1, Math.round(rect.height * dpr));
      if (feed.canvas.width !== width || feed.canvas.height !== height) {
        feed.canvas.width = width;
        feed.canvas.height = height;
        feed.ctx.fillStyle = "#05070c";
        feed.ctx.fillRect(0, 0, width, height);
      }
    }
  }

  push(frame: FrameMsg): void {
    if (frame.stream === "player") {
      this.draw(this.player, frame);
    } else if (frame.stream === "ghost") {
      this.draw(this.ghost, frame);
    }
  }

  private draw(feed: Feed, frame: FrameMsg): void {
    // Decode at most one image per feed at a time. Frames that arrive while the
    // browser is busy are dropped instead of building a queue.
    if (feed.busy) return;
    feed.busy = true;

    const image = new Image();
    image.onload = () => {
      fit(feed.ctx, image, image.naturalWidth || frame.width, image.naturalHeight || frame.height);
      feed.busy = false;
      if (!feed.hasFrame) {
        feed.hasFrame = true;
        if (feed === this.ghost) this.onGhostFrame?.();
      }
    };
    image.onerror = () => {
      feed.busy = false;
    };
    image.src = `data:image/${frame.format};base64,${frame.data}`;
  }

  get hasGhostFrame(): boolean {
    return this.ghost.hasFrame;
  }

  get hasPlayerFrame(): boolean {
    return this.player.hasFrame;
  }

  clear(): void {
    for (const feed of [this.ghost, this.player]) {
      feed.busy = false;
      feed.hasFrame = false;
      feed.ctx.fillStyle = "#05070c";
      feed.ctx.fillRect(0, 0, feed.canvas.width, feed.canvas.height);
    }
  }

  dispose(): void {
    this.observer.disconnect();
  }
}
