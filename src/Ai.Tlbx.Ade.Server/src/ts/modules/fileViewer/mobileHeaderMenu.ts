import { t } from '../i18n';

export type ViewerNavAction = 'back' | 'forward' | 'up';

export interface MobileOverflowMenuOptions {
  viewer: HTMLElement;
  navIcons: ReadonlyArray<readonly [ViewerNavAction, string]>;
  getNavigationBar: () => HTMLElement | null;
  onNavigate: (action: ViewerNavAction) => Promise<void>;
}

/**
 * Compact mobile overflow menu for the file-viewer modal header.
 * Hidden on desktop via CSS; delegates to the existing desktop buttons so DOM IDs stay intact.
 */
export function initMobileOverflowMenu({
  viewer,
  navIcons,
  getNavigationBar,
  onNavigate,
}: MobileOverflowMenuOptions): void {
  const actions = viewer.querySelector('.file-viewer-header-actions');
  const closeBtn = actions?.querySelector('.modal-close');
  if (!actions || !closeBtn) return;

  const menu = document.createElement('details');
  menu.className = 'file-viewer-mobile-menu';
  const summary = document.createElement('summary');
  summary.className = 'btn-icon file-viewer-mobile-menu-trigger';
  summary.textContent = '⋯';
  const actionsLabel = t('fileBrowser.actions');
  summary.title = actionsLabel;
  summary.setAttribute('aria-label', actionsLabel);

  const panel = document.createElement('div');
  panel.className = 'file-viewer-mobile-menu-panel';

  const navRow = document.createElement('div');
  navRow.className = 'file-viewer-mobile-menu-nav';
  const navSyncs: Array<() => void> = [];
  for (const [action, iconPath] of navIcons) {
    const button = document.createElement('button');
    const label = t(`fileViewer.${action}`);
    button.type = 'button';
    button.className = 'btn-icon';
    button.title = label;
    button.setAttribute('aria-label', label);
    button.innerHTML = `<svg width="14" height="14" viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true">${iconPath}</svg>`;
    button.addEventListener('click', () => {
      menu.open = false;
      void onNavigate(action);
    });
    navRow.appendChild(button);
    navSyncs.push(() => {
      const source = getNavigationBar()?.querySelector<HTMLButtonElement>(
        `[data-file-navigation="${action}"]`,
      );
      button.disabled = source ? source.disabled : true;
    });
  }
  panel.appendChild(navRow);

  const itemSpecs: ReadonlyArray<readonly [string, () => HTMLElement | null]> = [
    [
      t('fileBrowser.details'),
      () => actions.querySelector<HTMLElement>('[data-path-details="true"]'),
    ],
    [t('trust.copy'), () => viewer.querySelector<HTMLElement>('#file-viewer-copy')],
    [t('fileViewer.download'), () => viewer.querySelector<HTMLElement>('#file-viewer-download')],
  ];
  const itemSyncs: Array<() => void> = [];
  for (const [label, resolveSource] of itemSpecs) {
    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'file-viewer-mobile-menu-item';
    button.textContent = label;
    button.addEventListener('click', () => {
      menu.open = false;
      resolveSource()?.click();
    });
    panel.appendChild(button);
    itemSyncs.push(() => {
      const source = resolveSource();
      const hidden = !source || source.style.display === 'none' || source.hidden;
      button.hidden = hidden;
      if (source instanceof HTMLButtonElement) {
        button.disabled = source.disabled;
      }
    });
  }

  menu.addEventListener('toggle', () => {
    if (!menu.open) return;
    for (const sync of navSyncs) sync();
    for (const sync of itemSyncs) sync();
  });
  document.addEventListener('pointerdown', (event) => {
    if (menu.open && event.target instanceof Node && !menu.contains(event.target)) {
      menu.open = false;
    }
  });

  menu.append(summary, panel);
  actions.insertBefore(menu, closeBtn);
}
