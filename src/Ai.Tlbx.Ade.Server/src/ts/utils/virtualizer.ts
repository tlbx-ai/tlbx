const VIRTUALIZER_MEASUREMENT_WIDTH_BUCKET_SIZE_PX = 40;
const VIRTUALIZER_MEASUREMENT_MIN_WIDTH_PX = 240;
const VIRTUALIZER_HEIGHT_SAMPLE_LIMIT = 6;
const VIRTUALIZER_MEASUREMENT_BUCKET_LIMIT = 3;
const VIRTUALIZER_MEASUREMENT_ENTRY_LIMIT = 12000;
const DEFAULT_REPRESENTATIVE_ITEM_SIZE_PX = 72;

export interface VirtualizerIndexRange {
  start: number;
  end: number;
}

export interface VirtualizerWindow {
  start: number;
  end: number;
  topSpacerPx: number;
  bottomSpacerPx: number;
}

export interface VirtualizerRetainedWindowDescriptor {
  windowStart: number;
  windowEnd: number;
  totalCount: number;
}

export interface VirtualizerAnchor<TKey extends string = string> {
  key: TKey;
  topOffsetPx: number;
  absoluteIndex: number;
}

export interface VirtualizerMeasurementState<TKey extends string = string> {
  measuredSizes: Map<TKey, number>;
  observedSizes: Map<TKey, number>;
  measuredSizesByBucket: Map<number, Map<TKey, number>>;
  observedSizesByBucket: Map<number, Map<TKey, number>>;
  observedSizeSamplesByBucket: Map<number, Map<TKey, number[]>>;
  measuredWidthBucket: number;
  lastWindowKey: string | null;
}

export interface VirtualizerRenderedNode<TKey extends string = string> {
  key: TKey;
  node: HTMLElement;
  absoluteIndex: number;
}

export interface VirtualizerMeasuredItemChange {
  absoluteIndex: number;
  previousSize: number;
  nextSize: number;
  wasUnmeasured?: boolean;
}

type SizeResolver<TItem> = (item: TItem, index: number) => number;

export interface LayoutModel {
  prefixSizes: number[];
  totalSize: number;
}

function ensureBucket<T>(
  buckets: Map<number, Map<string, T>>,
  widthBucket: number,
): Map<string, T> {
  let bucket = buckets.get(widthBucket);
  if (!bucket) {
    bucket = new Map<string, T>();
    buckets.set(widthBucket, bucket);
  }

  return bucket;
}

function touchBucket<T>(buckets: Map<number, Map<string, T>>, widthBucket: number): Map<string, T> {
  const bucket = ensureBucket(buckets, widthBucket);
  buckets.delete(widthBucket);
  buckets.set(widthBucket, bucket);
  while (buckets.size > VIRTUALIZER_MEASUREMENT_BUCKET_LIMIT) {
    const oldestBucket = buckets.keys().next().value;
    if (oldestBucket === undefined) break;
    buckets.delete(oldestBucket);
  }
  return bucket;
}

function trimMeasurementEntries<T>(bucket: Map<string, T>): void {
  while (bucket.size > VIRTUALIZER_MEASUREMENT_ENTRY_LIMIT) {
    const oldestKey = bucket.keys().next().value;
    if (oldestKey === undefined) break;
    bucket.delete(oldestKey);
  }
}

function resolveMedian(sample: readonly number[], fallback: number): number {
  const numericSample = sample.filter((value) => Number.isFinite(value) && value > 0);
  if (numericSample.length === 0) {
    return fallback;
  }

  numericSample.sort((left, right) => left - right);
  return numericSample[Math.floor(numericSample.length / 2)] ?? fallback;
}

export function buildLayoutModel<TItem>(
  items: ReadonlyArray<TItem>,
  resolveItemSize: SizeResolver<TItem>,
): LayoutModel {
  const prefixSizes = new Array<number>(items.length + 1);
  prefixSizes[0] = 0;
  let cumulativeSize = 0;
  for (let index = 0; index < items.length; index += 1) {
    const item = items[index];
    cumulativeSize += item ? resolveItemSize(item, index) : 0;
    prefixSizes[index + 1] = cumulativeSize;
  }

  return {
    prefixSizes,
    totalSize: cumulativeSize,
  };
}

export function findFirstIntersectingIndex(
  prefixSizes: readonly number[],
  targetTop: number,
): number {
  let low = 1;
  let high = prefixSizes.length - 1;
  while (low < high) {
    const middle = Math.floor((low + high) / 2);
    if ((prefixSizes[middle] ?? 0) > targetTop) {
      high = middle;
    } else {
      low = middle + 1;
    }
  }

  return Math.max(0, Math.min(prefixSizes.length - 2, low - 1));
}

function findFirstEndAtOrAfter(prefixSizes: readonly number[], targetBottom: number): number {
  let low = 1;
  let high = prefixSizes.length - 1;
  while (low < high) {
    const middle = Math.floor((low + high) / 2);
    if ((prefixSizes[middle] ?? 0) >= targetBottom) {
      high = middle;
    } else {
      low = middle + 1;
    }
  }

  return Math.max(1, Math.min(prefixSizes.length - 1, low));
}

export function resolveVirtualizerMeasurementWidthBucket(clientWidth: number): number {
  return Math.max(
    VIRTUALIZER_MEASUREMENT_MIN_WIDTH_PX,
    Math.round(clientWidth / VIRTUALIZER_MEASUREMENT_WIDTH_BUCKET_SIZE_PX) *
      VIRTUALIZER_MEASUREMENT_WIDTH_BUCKET_SIZE_PX,
  );
}

export function resolveVirtualizerViewportWidth(
  viewport: Pick<HTMLDivElement, 'clientWidth'> | null | undefined,
): number | undefined {
  const clientWidth = Math.max(0, viewport?.clientWidth ?? 0);
  return clientWidth > 0 ? resolveVirtualizerMeasurementWidthBucket(clientWidth) : undefined;
}

export function resolveResizeObserverBorderBoxSize(record: ResizeObserverEntry): number {
  const borderBoxBlockSize = record.borderBoxSize[0]?.blockSize;
  if (
    borderBoxBlockSize !== undefined &&
    Number.isFinite(borderBoxBlockSize) &&
    borderBoxBlockSize > 0
  ) {
    return borderBoxBlockSize;
  }

  const measuredHeight = (record.target as HTMLElement).getBoundingClientRect().height;
  if (Number.isFinite(measuredHeight) && measuredHeight > 0) {
    return measuredHeight;
  }

  return record.contentRect.height;
}

export function activateVirtualizerMeasurementBucket(
  state: VirtualizerMeasurementState,
  clientWidth: number,
): number {
  const widthBucket = resolveVirtualizerMeasurementWidthBucket(clientWidth);
  const measuredSizes = touchBucket(state.measuredSizesByBucket, widthBucket);
  const observedSizes = touchBucket(state.observedSizesByBucket, widthBucket);
  touchBucket(state.observedSizeSamplesByBucket, widthBucket);
  const changed =
    state.measuredWidthBucket !== widthBucket ||
    state.measuredSizes !== measuredSizes ||
    state.observedSizes !== observedSizes;
  state.measuredWidthBucket = widthBucket;
  state.measuredSizes = measuredSizes;
  state.observedSizes = observedSizes;
  if (changed) {
    state.lastWindowKey = null;
  }

  return widthBucket;
}

export function recordMeasuredItemSize(
  state: VirtualizerMeasurementState,
  key: string,
  measuredSize: number,
  clientWidth: number,
): boolean {
  const widthBucket = activateVirtualizerMeasurementBucket(state, clientWidth);
  const normalizedSize = Math.max(1, Math.round(measuredSize));
  const previousMeasuredSize = state.measuredSizes.get(key);
  const sampleBuckets = ensureBucket(state.observedSizeSamplesByBucket, widthBucket);
  const samples = [...(sampleBuckets.get(key) ?? [])];
  if (samples[samples.length - 1] !== normalizedSize) {
    samples.push(normalizedSize);
    while (samples.length > VIRTUALIZER_HEIGHT_SAMPLE_LIMIT) {
      samples.shift();
    }
    sampleBuckets.set(key, samples);
  }

  const nextObservedSize = resolveMedian(samples, normalizedSize);
  const previousObservedSize = state.observedSizes.get(key);
  if (previousMeasuredSize === normalizedSize && previousObservedSize === nextObservedSize) {
    return false;
  }

  state.measuredSizes.set(key, normalizedSize);
  state.observedSizes.set(key, nextObservedSize);
  trimMeasurementEntries(state.measuredSizes);
  trimMeasurementEntries(state.observedSizes);
  trimMeasurementEntries(sampleBuckets);
  state.lastWindowKey = null;
  return true;
}

export function resolveRepresentativeItemSize(observedSizes?: Iterable<number> | null): number {
  const sample: number[] = [];
  if (observedSizes) {
    for (const value of observedSizes) {
      if (!Number.isFinite(value) || value <= 0) {
        continue;
      }

      sample.push(value);
    }
  }

  return resolveMedian(sample, DEFAULT_REPRESENTATIVE_ITEM_SIZE_PX);
}

export function computeVisibleRange<TItem>(args: {
  items: ReadonlyArray<TItem>;
  scrollTop: number;
  clientHeight: number;
  overscanItems?: number;
  resolveItemSize: SizeResolver<TItem>;
  layout?: LayoutModel | undefined;
}): VirtualizerIndexRange {
  const { items, scrollTop, clientHeight, overscanItems = 0, resolveItemSize } = args;
  if (items.length === 0) {
    return { start: 0, end: 0 };
  }

  const layout = args.layout ?? buildLayoutModel(items, resolveItemSize);
  const visibleStart = findFirstIntersectingIndex(layout.prefixSizes, scrollTop);
  const visibleEnd = Math.max(
    visibleStart + 1,
    Math.min(items.length, findFirstEndAtOrAfter(layout.prefixSizes, scrollTop + clientHeight)),
  );

  return {
    start: Math.max(0, visibleStart - Math.max(0, overscanItems)),
    end: Math.min(items.length, visibleEnd + Math.max(0, overscanItems)),
  };
}

export function computeVirtualWindow<TItem>(args: {
  items: ReadonlyArray<TItem>;
  scrollTop: number;
  clientHeight: number;
  overscanItems?: number;
  overscanPx?: number;
  resolveItemSize: SizeResolver<TItem>;
  layout?: LayoutModel | undefined;
}): VirtualizerWindow {
  const { items, resolveItemSize, scrollTop, clientHeight } = args;
  if (items.length === 0) return { start: 0, end: 0, topSpacerPx: 0, bottomSpacerPx: 0 };
  // Build once: range lookup and spacer geometry share the same prefix sums.
  const layout = args.layout ?? buildLayoutModel(items, resolveItemSize);
  const visibleStart = findFirstIntersectingIndex(layout.prefixSizes, scrollTop);
  const visibleEnd = Math.max(
    visibleStart + 1,
    Math.min(items.length, findFirstEndAtOrAfter(layout.prefixSizes, scrollTop + clientHeight)),
  );
  const overscan = Math.max(0, args.overscanItems ?? 0);
  let start = Math.max(0, visibleStart - overscan);
  let end = Math.min(items.length, visibleEnd + overscan);
  if (args.overscanPx !== undefined) {
    const margin = Math.max(0, args.overscanPx);
    start = Math.max(
      start,
      findFirstIntersectingIndex(layout.prefixSizes, Math.max(0, scrollTop - margin)),
    );
    end = Math.min(
      end,
      Math.max(
        visibleEnd,
        findFirstEndAtOrAfter(layout.prefixSizes, scrollTop + clientHeight + margin),
      ),
    );
  }
  const topSpacerPx = layout.prefixSizes[start] ?? 0;
  return {
    start,
    end,
    topSpacerPx,
    bottomSpacerPx: Math.max(0, layout.totalSize - (layout.prefixSizes[end] ?? layout.totalSize)),
  };
}

export function buildVirtualizerWindowKey(window: VirtualizerWindow): string {
  return `${window.start}:${window.end}`;
}

export function resolveViewportDrivenWindowCount(args: {
  viewport: Pick<HTMLDivElement, 'clientHeight'> | null | undefined;
  fetchAheadItems: number;
  fallbackCount: number;
  observedSizes?: Iterable<number> | null | undefined;
}): number {
  const clientHeight = Math.max(0, args.viewport?.clientHeight ?? 0);
  if (clientHeight <= 0) {
    return args.fallbackCount;
  }

  const representativeItemSize = resolveRepresentativeItemSize(args.observedSizes);
  const estimatedVisibleCount = Math.max(1, Math.ceil(clientHeight / representativeItemSize));
  return Math.max(
    estimatedVisibleCount + Math.max(0, args.fetchAheadItems) * 2,
    estimatedVisibleCount + 1,
  );
}

function resolveKernelBatchSize(budget: number, available: number, estimate: number): number {
  const maxBatch = Math.max(1, Math.floor(budget / 3));
  const minBatch = Math.min(80, maxBatch);
  const batch = Math.min(maxBatch, Math.max(minBatch, Math.ceil(estimate)));
  // Include a short tail in this read to avoid one more round trip.
  return available - batch < minBatch ? available : batch;
}

/**
 * Page by the remaining native scroll distance. A group of hundreds of
 * canonical tool events can occupy a single line in the projected list.
 * Grow before evicting anything and keep the reader in the overlap.
 */
export function resolveKernelWindowRequest(args: {
  viewport: Pick<HTMLElement, 'scrollTop' | 'clientHeight' | 'scrollHeight'>;
  retainedWindow: VirtualizerRetainedWindowDescriptor;
  maxCount: number;
  reserveScreens: number;
  navigationDirection?: 'earlier' | 'later' | null | undefined;
  anchorAbsoluteIndex?: number | null | undefined;
}): { startIndex: number; count: number } | null {
  const { windowStart, windowEnd, totalCount } = args.retainedWindow;
  const { scrollTop, scrollHeight, clientHeight } = args.viewport;
  const count = windowEnd - windowStart;
  if (count <= 0 || clientHeight <= 0 || count >= totalCount) return null;
  const below = Math.max(0, scrollHeight - clientHeight - scrollTop);
  const earlier = args.navigationDirection
    ? args.navigationDirection === 'earlier'
    : scrollTop < below;
  const remaining = earlier ? scrollTop : below;
  const reserve = clientHeight * args.reserveScreens;
  if (remaining > reserve) return null;

  // Replenish the reserve at the current display density, bounded
  // so a single sparse page cannot churn the entire retained interval.
  const budget = args.maxCount;
  const anchor = args.anchorAbsoluteIndex;
  const available = earlier ? windowStart : totalCount - windowEnd;
  const overlap = anchor == null ? 0 : earlier ? anchor - windowStart + 1 : windowEnd - anchor;
  const desired = resolveKernelBatchSize(
    budget,
    available,
    (count * reserve) / Math.max(1, scrollHeight),
  );
  // When the reader still occupies the far edge, avoid fetching just
  // a few rows on each successive frame.
  const extra = Math.min(desired, budget - overlap);
  if (extra <= 0 || (count >= budget && extra < desired && remaining > clientHeight * 2))
    return null;
  const nextCount = Math.min(budget, count + extra);
  return {
    startIndex: earlier ? windowStart - extra : windowEnd + extra - nextCount,
    count: nextCount,
  };
}

export function syncViewportScrollPosition(
  viewport: HTMLDivElement,
  targetScrollTop: number,
): boolean {
  const maxScrollTop = Math.max(0, viewport.scrollHeight - viewport.clientHeight);
  const nextScrollTop = Math.max(0, Math.min(targetScrollTop, maxScrollTop));
  if (Math.abs(nextScrollTop - viewport.scrollTop) <= 1) {
    return false;
  }

  viewport.scrollTop = nextScrollTop;
  return Math.abs(viewport.scrollTop - nextScrollTop) <= 1;
}

export function captureViewportAnchor<TKey extends string = string>(args: {
  viewport: HTMLDivElement;
  renderedNodes: Iterable<VirtualizerRenderedNode<TKey>>;
}): VirtualizerAnchor<TKey> | null {
  const viewportRect = args.viewport.getBoundingClientRect();
  let bestAnchor: VirtualizerAnchor<TKey> | null = null;
  for (const rendered of args.renderedNodes) {
    if (typeof rendered.node.getBoundingClientRect !== 'function') {
      continue;
    }

    const nodeRect = rendered.node.getBoundingClientRect();
    if (nodeRect.bottom < viewportRect.top || nodeRect.top > viewportRect.bottom) {
      continue;
    }

    const topOffsetPx = nodeRect.top - viewportRect.top;
    if (!bestAnchor || topOffsetPx < bestAnchor.topOffsetPx) {
      bestAnchor = {
        key: rendered.key,
        topOffsetPx,
        absoluteIndex: rendered.absoluteIndex,
      };
    }
  }

  return bestAnchor;
}

export function restoreViewportAnchor<TKey extends string = string>(args: {
  viewport: HTMLDivElement;
  anchor: VirtualizerAnchor<TKey>;
  resolveNode: (key: TKey) => HTMLElement | null | undefined;
}): boolean {
  const anchorNode = args.resolveNode(args.anchor.key);
  if (!anchorNode || typeof anchorNode.getBoundingClientRect !== 'function') {
    return false;
  }

  const viewportRect = args.viewport.getBoundingClientRect();
  const anchorRect = anchorNode.getBoundingClientRect();
  return syncViewportScrollPosition(
    args.viewport,
    args.viewport.scrollTop + (anchorRect.top - viewportRect.top - args.anchor.topOffsetPx),
  );
}

export function resolveScrollCompensationDelta(args: {
  changes: readonly VirtualizerMeasuredItemChange[];
  anchorAbsoluteIndex: number | null | undefined;
}): number {
  if (args.anchorAbsoluteIndex === null || args.anchorAbsoluteIndex === undefined) {
    return 0;
  }

  let delta = 0;
  for (const change of args.changes) {
    if (change.absoluteIndex >= args.anchorAbsoluteIndex) {
      continue;
    }

    delta += change.nextSize - change.previousSize;
  }

  return delta;
}
