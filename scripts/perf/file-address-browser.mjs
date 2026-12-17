// Run only from Tests (on demand). Exercise the shipped DOM/controller with deterministic API responses.
import { createRequire } from 'node:module';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import assert from 'node:assert/strict';
const require = createRequire(import.meta.url);
const { chromium } = require('../../docs/marketing/ScreenshotAutomation/node_modules/playwright');
const { build } = require('../../src/Ai.Tlbx.Ade.Server/node_modules/esbuild');
const base = resolve('src/Ai.Tlbx.Ade.Server/src');
const { outputFiles } = await build({
  stdin: {
    contents:
      "export {initI18n} from './modules/i18n'; export {createTreeView,applyTreeRoot} from './modules/fileBrowser/treeView'; export {buildLauncherModalShellHtml} from './modules/sessionLauncher/launcherRender'; export {renderPickerFolders} from './modules/filePickerRows'; export {setCachedHomeDefaults,setCachedTargetRoots} from './modules/sessionLauncher/launcherCache'; export {BrowserNavigation} from './modules/fileBrowser/navigation'; export {createViewerAddress} from './modules/fileViewer/viewerAddress'; export {$activeSessionId} from './stores';",
    resolveDir: resolve(base, 'ts'),
  },
  bundle: true,
  write: false,
  format: 'iife',
  globalName: 'explorer',
  platform: 'browser',
});
const browser = await chromium.launch({ channel: 'chrome' });
try {
  const page = await browser.newPage();
  const errors = [];
  page.on('pageerror', (error) => errors.push(error.message));
  page.setDefaultTimeout(5000);
  await page.route('https://explorer.test/**', (route) =>
    route.fulfill({
      contentType: 'text/html',
      body: '<!doctype html><main class="file-browser"></main>',
    }),
  );
  await page.route('https://explorer.test/locales/en.json*', (route) =>
    route.fulfill({
      contentType: 'application/json',
      path: resolve(base, 'static/locales/en.json'),
    }),
  );
  await page.goto('https://explorer.test/');
  await page.addStyleTag({
    content: readFileSync(resolve(base, 'static/css/app.css'), 'utf8'),
  });
  await page.addScriptTag({ content: outputFiles[0].text });
  await page.evaluate(async () => {
    await explorer.initI18n('en');
    const style = getComputedStyle(document.documentElement);
    for (const key of ['accent-blue', 'text-primary', 'text-secondary', 'text-muted']) {
      document.documentElement.style.setProperty(
        '--workspace-reading-' + key,
        style.getPropertyValue('--' + key),
      );
    }
    window.opened = [];
    window.requests = [];
    explorer.$activeSessionId.set('files-test');
    window.fetch = async (input) => {
      const url = new URL(input, location.href);
      const path = url.searchParams.get('path');
      requests.push([url.pathname, path]);
      if (url.pathname.endsWith('/tree'))
        return Response.json({
          entries: [],
          visibility: {
            shownCount: 0,
            totalCount: 0,
            excludedCount: 0,
            ignoreAvailable: true,
          },
        });
      const parts = path.split('/').filter(Boolean);
      const isDirectory = !path.endsWith('.txt');
      const parentPath = path === '/' ? null : path.slice(0, path.lastIndexOf('/')) || '/';
      const breadcrumbs = [{ name: '/', path: '/' }];
      let current = '';
      for (const name of parts.slice(0, isDirectory ? parts.length : -1)) {
        current += '/' + name;
        breadcrumbs.push({ name, path: current });
      }
      return Response.json({
        path,
        parentPath,
        breadcrumbs,
        exists: path !== '/missing',
        isDirectory,
        roots: [],
        file: isDirectory ? null : { name: parts.at(-1), fullPath: path, isDirectory: false },
      });
    };
    document.addEventListener('tlbx-session-here', (event) => {
      window.preset = event.detail;
    });
    const pane = new explorer.BrowserNavigation('files-test', {
      apply() {},
      confirm: async () => true,
      file: async (entry) => {
        opened.push(entry.fullPath);
        return true;
      },
    });
    const main = document.querySelector('main');
    main.innerHTML =
      '<div class="file-browser-layout"><div class="file-browser-tree"></div><div class="file-browser-detail"></div></div>';
    main.dataset.filePane = 'tree';
    explorer.setCachedHomeDefaults('local', {
      homePath: '/Home',
      path: '/Home',
      startPath: '/Home',
    });
    explorer.setCachedTargetRoots('local', [
      { name: '/', fullPath: '/' },
      ...Array.from({ length: 18 }, (_, i) => ({ name: 'Volume ' + i, fullPath: '/mnt/volume-' + i })),
    ]);
    pane.mount(main);
    document.querySelector('main').addEventListener('paste', (event) => pane.pasteAddress(event));
    await pane.navigate('/Home/A');
    const viewer = explorer.createViewerAddress(
      () => 'files-test',
      async (next) => {
        opened.push(next.path);
      },
    );
    document.body.append(viewer.root);
    viewer.root.id = 'viewer';
    viewer.show('/Home/A/old.txt');
  });
  const nav = page.locator('main');
  const input = nav.locator('.sl-path-input');
  assert.equal(await nav.locator('[aria-current]').innerText(), 'A');
  assert.equal(await input.isVisible(), false);
  await nav.locator('.sl-edit-path').click();
  assert.ok(await input.isVisible());
  await input.fill('/discard');
  await input.press('Escape');
  assert.equal(await input.inputValue(), '/Home/A');
  const paste = async (root, value) => {
    await root.locator('.sl-edit-path').click();
    await root.locator('.sl-path-input').evaluate((input, value) => {
      const clipboardData = new DataTransfer();
      clipboardData.setData('text/plain', value);
      input.dispatchEvent(
        new ClipboardEvent('paste', {
          clipboardData,
          bubbles: true,
          cancelable: true,
        }),
      );
    }, value);
  };
  await paste(nav, '"/Home/a/one & two.txt"');
  await page.waitForFunction(() => window.opened.length === 1);
  assert.equal(await input.inputValue(), '/Home/a');
  await nav.locator('.file-session-here').click();
  assert.equal(await page.evaluate(() => window.preset), '/Home/a');
  await nav.locator('[data-browser-navigation=back]').click();
  await page.waitForFunction(() => document.querySelector('main .sl-path-input').value === '/Home/A');
  await nav.locator('[data-browser-navigation=forward]').click();
  await page.waitForFunction(() => document.querySelector('main .sl-path-input').value === '/Home/a');
  await nav.locator('[data-crumb-path="/Home"]').click();
  await page.waitForFunction(() => document.querySelector('main .sl-path-input').value === '/Home');
  await paste(nav, '/missing');
  await nav.locator('[role=alert]').waitFor();
  await input.press('Escape');
  assert.equal(await input.inputValue(), '/Home');
  await paste(page.locator('#viewer'), '/Home/A/next.txt');
  await page.waitForFunction(() => window.opened.length === 2);
  assert.deepEqual(await page.evaluate(() => window.opened), ['/Home/a/one & two.txt', '/Home/A/next.txt']);
  await nav.evaluate((root) => {
    const clipboardData = new DataTransfer();
    clipboardData.setData('text/plain', '/Home/another.txt');
    root.dispatchEvent(
      new ClipboardEvent('paste', {
        clipboardData,
        bubbles: true,
        cancelable: true,
      }),
    );
  });
  await page.waitForFunction(() => window.opened.length === 3);
  assert.equal(await page.evaluate(() => window.opened[2]), '/Home/another.txt');
  assert.equal(
    await page.evaluate(
      () => requests.filter(([route, path]) => route.endsWith('/navigation') && path === '/Home/a').length,
    ),
    1,
    'Only Forward requires a separate folder lookup',
  );
  await page.evaluate(() => {
    document.querySelector('#viewer').remove();
    document.body.scrollTop = 0;
    window.scrollTo(0, 0);
    const tree = document.querySelector('.file-browser-tree');
    explorer.createTreeView(tree, 'files-test', () => {});
    const entries = ['Archive', 'Projects', 'projects', 'Notes & drafts', 'example.ts', 'readme.txt'].map(
      (name) => ({
        name,
        fullPath: '/Home/' + name,
        isDirectory: !name.includes('.'),
        size: 1024,
        modified: '2026-01-03T12:00:00Z',
      }),
    );
    explorer.applyTreeRoot('files-test', '/Home', {
      entries,
      visibility: { excludedCount: 0 },
    });
    const launcher = document.createElement('div');
    launcher.innerHTML = explorer.buildLauncherModalShellHtml();
    const list = launcher.querySelector('.sl-folder-list');
    const folders = entries.filter((item) => item.isDirectory);
    const render = (entries) =>
      explorer.renderPickerFolders(list, {
        entries,
        highlightedIndex: 0,
        filterQuery: '',
      });
    document.body.append(list);
    render(folders);
    const open = list.querySelector('.sl-folder-open');
    open.focus();
    render(folders.slice(0, 3));
    if (document.activeElement !== open || list.querySelectorAll('.sl-folder-row').length !== 3)
      throw Error('Folder focus or case lost');
    if (
      open.querySelector('svg').outerHTML !==
      tree.querySelector('[data-is-dir="true"] .sl-folder-icon svg').outerHTML
    )
      throw Error('Inconsistent folder icon');
    list.remove();
  });
  assert.equal(await nav.locator('.tree-node .sl-folder-icon svg').count(), 6);
  assert.ok(await nav.locator('.sl-places [data-place-path="/Home"]').isVisible());
  await nav.locator('.tree-node').first().locator('.sl-quick-launch-btn').click();
  assert.equal(await page.evaluate(() => window.preset), '/Home/Archive');
  assert.equal(await nav.locator('.tree-node.selected').count(), 0);
  await nav.locator('.tree-node').first().click();
  await nav
    .locator('.tree-node')
    .nth(1)
    .click({ modifiers: ['Control'] });
  assert.equal(await nav.locator('.tree-node.selected').count(), 2);
  await page.mouse.move(10, 10);
  assert.ok(
    await nav.locator('.file-browser-upload-btn').evaluate((button) => {
      const icon = button.querySelector('svg').getBoundingClientRect();
      const text = button.querySelector('.file-toolbar-label').getBoundingClientRect();
      return icon.right <= text.left && icon.bottom >= text.top;
    }),
  );
  await page.screenshot({ path: 'TestResults/file-picker.png' });
  assert.ok(
    await nav
      .locator('.tree-node.selected')
      .first()
      .evaluate((el) => getComputedStyle(el).backgroundColor !== 'rgba(0, 0, 0, 0)'),
  );
  await page.setViewportSize({ width: 390, height: 720 });
  assert.equal(await nav.locator('.sl-places').isVisible(), false);
  assert.ok(await nav.locator('.sl-toolbar').evaluate((el) => el.scrollWidth <= el.clientWidth));
  await nav.locator('.file-locations-menu summary').click();
  await nav.locator('.file-locations-list [data-place-path="/"]').waitFor();
  const locations = nav.locator('.file-locations-list');
  assert.ok(
    await locations.evaluate((el) => el.scrollWidth <= el.clientWidth && el.scrollHeight > el.clientHeight),
  );
  await page.screenshot({ path: 'TestResults/file-picker-mobile.png' });
  await nav.locator('.file-locations-list [data-place-path="/"]').click();
  await page.waitForFunction(() => document.querySelector('main .sl-path-input').value === '/');
  assert.deepEqual(errors, []);
  console.log(
    'Chrome passed: edit, Escape, quoted paste, case-distinct parent, launch preset, Back, Forward, breadcrumb, missing path and viewer paste.',
  );
} finally {
  await browser.close();
}
