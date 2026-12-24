import { reconcileKeyedChildren } from '../../utils/domReconcile';
import { fileBrowserIcon } from '../fileBrowser/icons';
import { getCurrentLocale, t } from '../i18n';
import { createImageView } from './imageView';
import { FileViewLoad } from './loadState';
import { buildViewUrl, getFileName, joinPath } from './rendering';
import { downloadFile } from './shared';
import { scanImages } from './navigationApi';

type Photo = { path: string; time: number };
type Group = 'all' | 'year' | 'month' | 'day';
type Row = { top: number; index: number; label?: string };
type GalleryPosition = { path: string; offset: number };
type Tile = { top: number; left: number; path: string; label?: string };
function button(label: string, icon?: 'back' | 'download' | 'viewIcons'): HTMLButtonElement {
  const element = document.createElement('button');
  element.type = 'button';
  element.title = label;
  element.setAttribute('aria-label', label);
  if (icon) element.innerHTML = fileBrowserIcon(icon, 16);
  if (!icon || icon === 'back') element.append(label);
  return element;
}

export function galleryButton(open: () => void): HTMLButtonElement {
  const launch = button(t('fileViewer.gallery.title'), 'viewIcons');
  launch.className = 'sl-icon-btn file-gallery-launch';
  launch.append(document.createElement('span'));
  setGalleryMode(launch, false);
  launch.onclick = open;
  return launch;
}

export function setGalleryMode(launch: HTMLButtonElement, active: boolean): void {
  launch.setAttribute('aria-pressed', String(active));
  launch.title = t(active ? 'fileBrowser.backToFiles' : 'fileViewer.gallery.title');
  launch.setAttribute('aria-label', launch.title);
  const label = launch.querySelector('span');
  if (label) label.textContent = active ? t('fileBrowser.files') : launch.title;
  const icon = launch.querySelector('svg');
  if (icon) icon.outerHTML = fileBrowserIcon(active ? 'viewDetails' : 'viewIcons', 16);
}

function dateKey(time: number, group: Group): number {
  const date = new Date(time);
  return (
    date.getFullYear() * 10000 +
    (group === 'year' ? 0 : (date.getMonth() + 1) * 100) +
    (group === 'day' ? date.getDate() : 0)
  );
}

const gap = 4;
const heading = 36;

export class ImageGallery {
  readonly root = document.createElement('div');
  private readonly bar = document.createElement('div');
  private readonly status = document.createElement('span');
  private readonly viewport = document.createElement('div');
  private readonly grid = document.createElement('div');
  private readonly detail = document.createElement('div');
  private readonly items: Photo[] = [];
  private ordered: Photo[] = [];
  private group: Group = 'all';
  private rows: Row[] = [];
  private columns = 1;
  private stride = 1;
  private selected = '';
  private width = 0;
  private height = 0;
  private anchor: GalleryPosition | null = null;
  private photo: FileViewLoad | null = null;
  private lastPaint = -Infinity;
  private pending = 0;
  private dirty = false;

  constructor(private readonly load: FileViewLoad) {
    this.root.className = 'file-gallery';
    this.bar.title = t('fileViewer.modified');
    this.bar.className = 'file-gallery-bar';
    this.viewport.className = 'file-gallery-viewport';
    this.grid.className = 'file-gallery-grid';
    this.detail.className = 'file-gallery-detail';
    this.detail.hidden = true;
    this.viewport.append(this.grid);
    this.root.append(this.bar, this.viewport, this.detail);
    for (const group of ['all', 'year', 'month', 'day'] as const) {
      const control = button(t(`fileViewer.gallery.${group}`));
      control.setAttribute('aria-pressed', String(group === this.group));
      control.onclick = () => {
        if (group === this.group) return;
        this.group = group;
        for (const item of this.bar.querySelectorAll('button'))
          item.setAttribute('aria-pressed', String(item === control));
        this.anchor = null;
        this.viewport.scrollTop = 0;
        this.layout();
      };
      this.bar.append(control);
    }
    this.status.setAttribute('role', 'status');
    this.status.textContent = t('fileViewer.loading');
    this.bar.append(this.status);
    const resize = new ResizeObserver(() => {
      if (this.width !== this.viewport.clientWidth || this.height !== this.viewport.clientHeight) {
        this.reflow();
      }
    });
    resize.observe(this.viewport);
    this.viewport.onscroll = () => {
      if (Math.abs(this.viewport.scrollTop - this.lastPaint) > this.stride / 2) this.paint();
    };
    load.signal.addEventListener(
      'abort',
      () => {
        resize.disconnect();
        window.clearTimeout(this.pending);
        this.photo?.abort();
        for (const img of this.grid.querySelectorAll('img')) img.removeAttribute('src');
        // Closing a viewer hides its host. Detach handlers and their potentially large photo list.
        this.root.remove();
      },
      { once: true },
    );
    void scanImages(load, load.path, true, (items, state) => {
      const first = !this.items.length;
      for (const [name, time] of items) this.items.push({ path: joinPath(load.path, name), time });
      this.status.textContent = [
        this.items.length || !state.complete
          ? String(this.items.length)
          : t('fileViewer.gallery.empty'),
        state.complete ? '' : '…',
        state.skipped ? ` · ${state.skipped} ${t('fileViewer.gallery.skipped')}` : '',
      ].join('');
      this.dirty ||= items.length > 0;
      if (this.photo || !this.dirty) return;
      if (first || state.complete) this.layout();
      else if (!this.pending)
        this.pending = window.setTimeout(() => {
          this.layout();
        }, 180);
    }).catch(() => {
      if (!load.signal.aborted) this.status.textContent = t('fileViewer.failedToList');
    });
  }

  reflow(): void {
    if (this.photo) this.dirty = true;
    else this.layout(this.anchor);
  }

  back(): boolean {
    if (!this.photo) return false;
    this.photo.abort();
    this.photo = null;
    this.detail.replaceChildren();
    this.detail.hidden = true;
    this.viewport.inert = this.bar.inert = false;
    // Reflow around the original tile if the pane resized or the scan continued.
    if (this.dirty || this.width !== this.viewport.clientWidth) this.layout(this.anchor);
    const tile = this.grid.querySelector<HTMLButtonElement>('[aria-current=true]');
    tile?.focus({ preventScroll: true });
    return true;
  }

  private topForIndex(index: number): number | undefined {
    for (let i = this.rows.length - 1; i >= 0; i--) {
      const row = this.rows[i];
      if (row && !row.label && row.index <= index) return row.top;
    }
    return undefined;
  }

  private show(path: string, paths: readonly string[]): void {
    this.photo?.abort();
    this.photo = new FileViewLoad(path, this.load.sessionId, this.detail);
    const back = button(t('fileViewer.gallery.back'), 'back');
    back.onclick = () => {
      this.back();
    };
    const name = document.createElement('span');
    name.textContent = getFileName(path);
    name.title = path;
    const download = button(t('fileViewer.download'), 'download');
    download.onclick = () => {
      downloadFile(path, this.load.sessionId);
    };
    const header = document.createElement('div');
    header.className = 'file-gallery-bar';
    header.append(back, name, download);
    const image = createImageView(
      buildViewUrl(path, this.load.sessionId ?? ''),
      getFileName(path),
      this.photo,
      paths,
      (next) => {
        this.show(next, paths);
      },
    );
    this.detail.replaceChildren(header, image);
    this.detail.hidden = false;
    this.viewport.inert = this.bar.inert = true;
    back.focus({ preventScroll: true });
  }

  private layout(position: GalleryPosition | null = null): void {
    window.clearTimeout(this.pending);
    this.pending = 0;
    const width = this.viewport.clientWidth;
    if (!width || this.photo || this.load.signal.aborted) return;
    this.width = width;
    this.height = this.viewport.clientHeight;
    this.columns = Math.max(1, Math.floor((width + gap) / (width < 520 ? 108 : 158)));
    this.stride = (width + gap) / this.columns;
    this.ordered =
      this.group === 'all' ? this.items : [...this.items].sort((a, b) => b.time - a.time);
    this.rows = [];
    let top = 0;
    if (this.group === 'all') {
      top = Math.ceil(this.items.length / this.columns) * this.stride;
    } else {
      const format = new Intl.DateTimeFormat(getCurrentLocale(), {
        year: 'numeric',
        ...(this.group !== 'year' ? { month: 'long' } : {}),
        ...(this.group === 'day' ? { day: 'numeric' } : {}),
      });
      let previous = -1;
      let start = 0;
      this.ordered.forEach(({ time }, index) => {
        const key = dateKey(time, this.group);
        if (key !== previous) {
          this.rows.push({ top, index, label: format.format(time) });
          top += heading;
          previous = key;
          start = index;
        }
        if ((index - start) % this.columns === 0) {
          this.rows.push({ top, index });
          top += this.stride;
        }
      });
    }
    this.dirty = false;
    this.grid.style.height = `${top}px`;
    if (position) this.restore(position);
    this.paint();
    // Keep the same anchor across successive resizes until the user actually scrolls.
    if (position) this.anchor = position;
  }

  private restore(position: GalleryPosition): void {
    const index = this.ordered.findIndex((item) => item.path === position.path);
    if (index < 0) return;
    const top =
      this.group === 'all'
        ? Math.floor(index / this.columns) * this.stride
        : this.topForIndex(index);
    const lastOffset = Math.max(0, this.viewport.clientHeight - this.stride);
    if (top !== undefined) this.viewport.scrollTop = top - Math.min(lastOffset, position.offset);
  }

  private visibleTiles(): Tile[] {
    const min = Math.max(0, this.viewport.scrollTop - this.stride);
    const max = this.viewport.scrollTop + this.viewport.clientHeight + this.stride;
    const tiles: Tile[] = [];
    const row = (top: number, start: number, end: number): void => {
      for (let i = start; i < end; i++) {
        const item = this.ordered[i];
        if (!item) break;
        tiles.push({ top, left: (i - start) * this.stride, path: item.path });
      }
    };
    if (this.group === 'all') {
      for (let i = Math.floor(min / this.stride); i * this.stride < max; i++)
        row(i * this.stride, i * this.columns, (i + 1) * this.columns);
    } else {
      let low = 0,
        high = this.rows.length;
      while (low < high) {
        const mid = (low + high) >>> 1;
        if ((this.rows[mid]?.top ?? 0) < min) low = mid + 1;
        else high = mid;
      }
      for (let i = Math.max(0, low - 1); i < this.rows.length; i++) {
        const current = this.rows[i];
        if (!current || current.top > max) break;
        if (current.label)
          tiles.push({ top: current.top, left: 0, path: '', label: current.label });
        else row(current.top, current.index, this.rows[i + 1]?.index ?? this.ordered.length);
      }
    }
    return tiles;
  }

  private paint(): void {
    if (this.photo || this.load.signal.aborted || this.viewport.clientWidth !== this.width) return;
    this.lastPaint = this.viewport.scrollTop;
    const tiles = this.visibleTiles();
    const first = tiles.find((tile) => tile.path && tile.top >= this.lastPaint);
    this.anchor = first ? { path: first.path, offset: first.top - this.lastPaint } : null;
    reconcileKeyedChildren(this.grid, tiles, {
      key: (tile) => tile.path || `heading:${tile.label}`,
      create: (tile) => this.createTile(tile),
      patch: (element, tile) => {
        element.style.transform = `translate(${tile.left}px,${tile.top}px)`;
        if (tile.path) {
          element.style.width = element.style.height = `${this.stride - gap}px`;
          element.setAttribute('aria-current', String(tile.path === this.selected));
        }
      },
      destroy: (element) => {
        element.querySelector('img')?.removeAttribute('src');
      },
    });
  }

  private createTile(tile: Tile): HTMLElement {
    if (tile.label) {
      const title = document.createElement('h3');
      title.textContent = tile.label;
      return title;
    }
    const path = tile.path;
    const tileButton = document.createElement('button');
    tileButton.type = 'button';
    tileButton.title = path;
    const image = document.createElement('img');
    image.alt = getFileName(path);
    image.decoding = 'async';
    const params = new URLSearchParams({ path, tile: 'true' });
    if (this.load.sessionId) params.set('sessionId', this.load.sessionId);
    image.src = /\.(?:avif|ico)$/i.test(path)
      ? buildViewUrl(path, this.load.sessionId ?? '')
      : `/api/files/thumbnail?${params}`;
    tileButton.append(image);
    tileButton.onclick = () => {
      this.selected = path;
      this.paint();
      this.anchor = {
        path,
        offset: tileButton.getBoundingClientRect().top - this.viewport.getBoundingClientRect().top,
      };
      this.show(
        path,
        this.ordered.map((item) => item.path),
      );
    };
    return tileButton;
  }
}
