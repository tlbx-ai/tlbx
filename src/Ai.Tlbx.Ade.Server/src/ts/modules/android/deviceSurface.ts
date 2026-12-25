import type { DeviceKeyboard } from './deviceKeyboard';
import { mapDevicePoint } from './deviceVideoStream';

type Surface = HTMLCanvasElement | HTMLImageElement;
type Size = { width: number; height: number };
type Point = { x: number; y: number };

interface SurfaceInput {
  dimensions: Size | undefined;
  keyboard: DeviceKeyboard | undefined;
  phone: boolean;
  liveTouch: boolean;
  longPress: boolean;
  rotary: boolean;
}

interface Contact {
  id: number;
  surface: Surface;
  start: Point;
  clientX: number;
  clientY: number;
  startedAt: number;
  live: Size | undefined;
  moveFrame?: number;
  pending?: Point;
}

/** One captured pointer across the live canvas and still-image fallback. */
export class DeviceSurface {
  private contact: Contact | null = null;
  private lastWheelSwipeAt = 0;

  constructor(
    private readonly input: () => SurfaceInput | null,
    private readonly send: (
      action: 'tap' | 'swipe' | 'rotary',
      payload: Record<string, unknown>,
    ) => void,
    private readonly sendLive: (payload: Record<string, unknown>) => void,
  ) {}

  get touching(): boolean {
    return !!this.contact?.live;
  }

  bind(canvas: HTMLCanvasElement | null, image: HTMLImageElement | null): void {
    if (canvas) this.attach(canvas);
    if (image) this.attach(image);
    // Let a mouse start just outside the rendered bottom bezel. Mapping
    // clamps it to the last row, including when the canvas is letterboxed.
    canvas
      ?.closest<HTMLElement>('.android-device-stage')
      ?.addEventListener('pointerdown', (event) => {
        if (event.target === canvas || event.pointerType !== 'mouse' || !this.input()?.liveTouch)
          return;
        const rect = canvas.getBoundingClientRect();
        if (
          event.clientY >= rect.bottom &&
          event.clientY <= rect.bottom + 10 &&
          event.clientX >= rect.left &&
          event.clientX <= rect.right
        )
          this.down(canvas, event);
      });
    window.addEventListener('blur', () => {
      this.cancel();
    });
    document.addEventListener('visibilitychange', () => {
      if (document.hidden) this.cancel();
    });
  }

  private attach(surface: Surface): void {
    const el: HTMLElement = surface;
    el.addEventListener('pointerdown', (event) => {
      this.down(surface, event);
    });
    el.addEventListener('pointermove', (event) => {
      this.move(event);
    });
    el.addEventListener('pointerup', (event) => {
      this.up(event);
    });
    const cancel = (event: PointerEvent): void => {
      if (this.contact?.id === event.pointerId) this.cancel();
    };
    el.addEventListener('pointercancel', cancel);
    el.addEventListener('lostpointercapture', cancel);
    el.addEventListener(
      'wheel',
      (event) => {
        this.wheel(surface, event);
      },
      { passive: false },
    );
  }

  private release(): void {
    const contact = this.contact;
    this.contact = null;
    if (contact?.moveFrame !== undefined) cancelAnimationFrame(contact.moveFrame);
    if (contact?.surface.hasPointerCapture(contact.id))
      contact.surface.releasePointerCapture(contact.id);
  }

  cancel(): void {
    const live = this.contact?.live;
    this.release();
    if (live) this.sendLive({ type: 'touchCancel', ...live });
    this.lastWheelSwipeAt = 0;
  }

  private down(surface: Surface, event: PointerEvent): void {
    if (this.contact || !event.isPrimary || event.button !== 0) return;
    const input = this.input();
    if (!input) return;
    const start = mapDevicePoint(surface, event.clientX, event.clientY, input.dimensions);
    if (!start) return;

    input.keyboard?.flush();
    if (event.pointerType === 'mouse') {
      event.preventDefault();
      input.keyboard?.focus();
    }
    surface.setPointerCapture(event.pointerId);
    const live = input.liveTouch ? input.dimensions : undefined;
    this.contact = {
      id: event.pointerId,
      surface,
      start,
      clientX: event.clientX,
      clientY: event.clientY,
      startedAt: performance.now(),
      live,
    };
    if (live) this.sendLive({ type: 'touchStart', ...live, x: start.x, y: start.y });
  }

  private move(event: PointerEvent): void {
    const contact = this.contact;
    if (!contact?.live || contact.id !== event.pointerId) return;
    const point = mapDevicePoint(contact.surface, event.clientX, event.clientY, contact.live);
    if (!point) {
      this.cancel();
      return;
    }
    // Down and up never wait for a repaint. Coalesce only intermediate moves.
    contact.pending = { x: point.x, y: point.y };
    if (contact.moveFrame !== undefined) return;
    contact.moveFrame = requestAnimationFrame(() => {
      delete contact.moveFrame;
      if (this.contact === contact)
        this.sendLive({ type: 'touchMove', ...contact.live, ...contact.pending });
    });
  }

  private up(event: PointerEvent): void {
    const contact = this.contact;
    if (!contact || contact.id !== event.pointerId) return;
    const input = this.input();
    const point =
      input && mapDevicePoint(contact.surface, event.clientX, event.clientY, input.dimensions);
    if (!input || !point) {
      this.cancel();
      return;
    }
    this.release();
    this.ripple(contact.surface, event);
    const { x, y } = point;
    if (contact.live) {
      this.sendLive({ type: 'touchEnd', ...contact.live, x, y });
      return;
    }

    const held = Math.round(performance.now() - contact.startedAt);
    const distance = Math.hypot(event.clientX - contact.clientX, event.clientY - contact.clientY);
    if (distance > 12) {
      this.send('swipe', {
        x1: contact.start.x,
        y1: contact.start.y,
        x2: x,
        y2: y,
        durationMs: Math.max(120, Math.min(1200, held)),
      });
    } else {
      this.send('tap', {
        x,
        y,
        durationMs: input.longPress && held >= 450 ? Math.min(held, 1500) : undefined,
      });
    }
  }

  private wheel(surface: Surface, event: WheelEvent): void {
    const input = this.input();
    if (!input || Math.abs(event.deltaY) < 4) return;
    event.preventDefault();
    const now = Date.now();
    if (input.rotary) {
      if (this.contact || now - this.lastWheelSwipeAt < 60) return;
      this.lastWheelSwipeAt = now;
      const step = Math.max(1, Math.min(6, Math.round(Math.abs(event.deltaY) / 40)));
      this.send('rotary', { delta: event.deltaY > 0 ? -step : step });
      return;
    }
    if (this.contact || now - this.lastWheelSwipeAt < (input.phone ? 220 : 140)) return;
    this.lastWheelSwipeAt = now;
    const center = mapDevicePoint(surface, event.clientX, event.clientY, input.dimensions);
    if (!center) return;
    const span = Math.round(center.height * 0.22);
    const dir = event.deltaY > 0 ? -1 : 1;
    const margin = Math.round(center.height * 0.06);
    const y1 = Math.max(
      margin + (dir < 0 ? span : 0),
      Math.min(center.height - margin - (dir > 0 ? span : 0), center.y),
    );
    this.send('swipe', { x1: center.x, y1, x2: center.x, y2: y1 + dir * span, durationMs: 180 });
  }

  private ripple(surface: Surface, event: PointerEvent): void {
    const ripple = document.getElementById('android-device-ripple');
    const viewport = surface.parentElement;
    if (!ripple || !viewport) return;
    const rect = viewport.getBoundingClientRect();
    ripple.style.left = `${event.clientX - rect.left}px`;
    ripple.style.top = `${event.clientY - rect.top}px`;
    ripple.classList.remove('hidden');
    ripple.style.animation = 'none';
    ripple.getBoundingClientRect();
    ripple.style.animation = '';
  }
}
