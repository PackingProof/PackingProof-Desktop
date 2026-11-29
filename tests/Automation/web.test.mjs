import assert from 'node:assert/strict';
import test from 'node:test';
import fs from 'node:fs/promises';
import path from 'node:path';
import { chromium } from 'playwright-core';

const baseUrl = process.env.EPM_AUTOMATION_BASE_URL;
const screenshotsDir = process.env.EPM_AUTOMATION_SCREENSHOTS_DIR || '';

async function captureScreenshot(page, name) {
  if (!screenshotsDir) return;
  await fs.mkdir(screenshotsDir, { recursive: true });
  await page.screenshot({
    path: path.join(screenshotsDir, `${name}.png`),
    fullPage: true
  });
}

// 二维码格式随宿主不同：WPF 宿主输出 PNG，无头自动化宿主与 macOS 备份主机输出内置 SVG。
// 断言只要求"真的渲染出一张二维码图片"，不锁死格式；同时确认图片已经解码成功。
const qrDataUri = /^data:image\/(?:png|svg\+xml);base64,/;
async function waitForQr(page, selector) {
  await assert.doesNotReject(() => page.waitForFunction(
    ({ selector, pattern }) => {
      const image = document.querySelector(selector);
      return !!image
        && new RegExp(pattern).test(image.getAttribute('src') || '')
        && image.complete
        && image.naturalWidth > 0;
    },
    { selector, pattern: qrDataUri.source }
  ));
}

async function assertDownloadActionsWithinCards(page) {
  const cards = await page.locator('.app-download-platform').evaluateAll(platforms =>
    platforms.map(platform => {
      const rect = platform.getBoundingClientRect();
      return {
        left: rect.left,
        right: rect.right,
        buttons: [...platform.querySelectorAll('.app-download-actions .btn')].map(button => {
          const box = button.getBoundingClientRect();
          return {
            left: box.left,
            right: box.right,
            top: box.top,
            bottom: box.bottom,
            scrollWidth: button.scrollWidth,
            clientWidth: button.clientWidth
          };
        })
      };
    }));

  assert.equal(cards.length, 2);
  for (const card of cards) {
    assert.equal(card.buttons.length, 2);
    for (const button of card.buttons) {
      assert.ok(button.left >= card.left - 1, 'download action should stay inside its platform card');
      assert.ok(button.right <= card.right + 1, 'download action should not overflow its platform card');
      assert.ok(button.scrollWidth <= button.clientWidth + 1, 'download action text should not be clipped');
    }
    assert.ok(
      card.buttons[0].bottom <= card.buttons[1].top + 1
        || card.buttons[1].bottom <= card.buttons[0].top + 1,
      'download action buttons must not overlap'
    );
  }
}

async function assertHeaderTitleNotTruncated(page) {
  const metrics = await page.locator('.title-block h1 a').evaluate(link => ({
    clientWidth: link.clientWidth,
    scrollWidth: link.scrollWidth,
    text: link.innerText
  }));
  assert.ok(
    metrics.scrollWidth <= metrics.clientWidth + 1,
    `header title is truncated despite available space: ${metrics.text}`
  );
}

async function assertMetadataOrderedAsTwoRows(page) {
  const cells = await page.locator('.video-item .meta-grid').first().evaluate(metadata =>
    [...metadata.querySelectorAll('.meta-cell')].map(cell => {
      const box = cell.getBoundingClientRect();
      return {
        text: cell.textContent.trim(),
        left: box.left,
        right: box.right,
        top: box.top,
        bottom: box.bottom
      };
    })
  );
  const [date, duration, size] = cells;
  assert.ok(duration && size && date, 'metadata should contain date, duration and size');
  assert.match(duration.text, /^(\d+(?:\.\d+)?s|照片|Photo|写真)$/, 'duration cell should show seconds or photo type');
  assert.ok(Math.abs(duration.top - size.top) <= 1, 'duration and size should share the top row');
  assert.ok(date.top >= duration.bottom - 1, 'date should sit below duration and size');
  assert.ok(size.left - duration.right <= 13, 'duration and size should stay close together');
}

async function assertMetadataSharesMediumRow(page) {
  const metrics = await page.locator('.video-item').first().evaluate(item => {
    const main = item.querySelector('.video-main').getBoundingClientRect();
    const metadata = item.querySelector('.meta-grid').getBoundingClientRect();
    const actions = item.querySelector('.video-actions').getBoundingClientRect();
    return {
      main: { left: main.left, right: main.right, top: main.top, bottom: main.bottom },
      metadata: { left: metadata.left, right: metadata.right, top: metadata.top, bottom: metadata.bottom },
      actions: { left: actions.left, right: actions.right, top: actions.top, bottom: actions.bottom }
    };
  });
  assert.ok(
    metrics.metadata.top < metrics.main.bottom && metrics.metadata.bottom > metrics.main.top,
    `metadata should share the thumbnail row: ${JSON.stringify(metrics)}`
  );
  assert.ok(metrics.metadata.left >= metrics.main.right, 'metadata should sit between the recording and actions');
  assert.ok(metrics.metadata.right <= metrics.actions.left, 'metadata should not overlap the action buttons');
}

async function assertMetadataOrderedAsSingleRow(page) {
  const metrics = await page.locator('.video-item').first().evaluate(item => {
    const rect = element => element.getBoundingClientRect();
    const thumb = rect(item.querySelector('.video-thumb'));
    const copy = rect(item.querySelector('.video-main > div'));
    const metadata = rect(item.querySelector('.meta-grid'));
    const actions = rect(item.querySelector('.video-actions'));
    const cells = [...item.querySelectorAll('.meta-grid .meta-cell')].map(cell => {
      const box = cell.getBoundingClientRect();
      return {
        text: cell.textContent.trim(),
        left: box.left,
        right: box.right,
        top: box.top,
        bottom: box.bottom
      };
    });
    return {
      thumb: { left: thumb.left, right: thumb.right, top: thumb.top, bottom: thumb.bottom, width: thumb.width },
      copy: { left: copy.left, right: copy.right, top: copy.top, bottom: copy.bottom },
      metadata: { left: metadata.left, right: metadata.right, top: metadata.top, bottom: metadata.bottom },
      actions: { left: actions.left, right: actions.right },
      cells
    };
  });
  const [date, duration, size] = metrics.cells;
  assert.ok(
    Math.max(date.top, duration.top, size.top) - Math.min(date.top, duration.top, size.top) <= 1,
    'date, duration and size should share one row'
  );
  assert.match(duration.text, /^(\d+(?:\.\d+)?s|照片|Photo|写真)$/, 'duration cell should show seconds or photo type');
  assert.ok(duration.left - date.right <= 13, 'date should sit at the left of the metadata row');
  assert.ok(size.left - duration.right <= 13, 'duration and size should stay close together');
  assert.ok(date.left < duration.left && duration.left < size.left, 'metadata order should be date, duration, size');
  assert.ok(metrics.thumb.width >= 95, 'medium-width thumbnail should be enlarged');
  assert.ok(metrics.metadata.left >= metrics.thumb.right, 'metadata should sit beside the thumbnail');
  assert.ok(metrics.metadata.top >= metrics.copy.bottom - 1, 'metadata should sit below the order and tags');
  assert.ok(metrics.metadata.right <= metrics.actions.left, 'metadata should not overlap action buttons');
  assert.ok(metrics.metadata.bottom <= metrics.thumb.bottom + 1, 'metadata should stay inside the thumbnail height');
}

async function assertMediumActionLayout(page) {
  const metrics = await page.locator('.video-item .video-actions').first().evaluate(actions => {
    const actionsRect = actions.getBoundingClientRect();
    const play = actions.querySelector('.btn-play').getBoundingClientRect();
    const [clip, download] = [...actions.querySelectorAll('.btn-sm:not(.btn-play)')]
      .map(button => button.getBoundingClientRect());
    return {
      actions: { left: actionsRect.left, right: actionsRect.right, width: actionsRect.width },
      play: { left: play.left, right: play.right, top: play.top, bottom: play.bottom },
      clip: { left: clip.left, right: clip.right, top: clip.top, bottom: clip.bottom },
      download: { left: download.left, right: download.right, top: download.top, bottom: download.bottom }
    };
  });
  assert.ok(metrics.actions.width <= 169, 'medium-width action area should stay narrow');
  assert.ok(metrics.play.top < metrics.clip.top, 'play should occupy the first action row');
  assert.ok(Math.abs(metrics.clip.top - metrics.download.top) <= 1, 'clip and download should share the second row');
  assert.ok(metrics.play.left <= metrics.clip.left + 1, 'play should span left to the lower buttons');
  assert.ok(metrics.play.right >= metrics.download.right - 1, 'play should span across the lower buttons');
  for (const button of [metrics.play, metrics.clip, metrics.download]) {
    assert.ok(button.left >= metrics.actions.left - 1 && button.right <= metrics.actions.right + 1,
      'action buttons should stay inside the action area');
  }
}

async function assertCompactMobileVideoItemLayout(page) {
  const metrics = await page.locator('.video-item').first().evaluate(item => {
    const rect = element => element.getBoundingClientRect();
    const order = rect(item.querySelector('.order-line'));
    const thumb = rect(item.querySelector('.video-thumb'));
    const tags = rect(item.querySelector('.tag-line'));
    const metadata = rect(item.querySelector('.meta-grid'));
    const actions = rect(item.querySelector('.video-actions'));
    const metaCells = [...item.querySelectorAll('.meta-grid .meta-cell')].map(cell => {
      const box = rect(cell);
      return {
        text: cell.textContent.trim(),
        left: box.left,
        right: box.right,
        top: box.top,
        bottom: box.bottom
      };
    });
    const tagChildren = [...item.querySelectorAll('.tag-line .mode-badge, .tag-line .status-badge')].map(child => {
      const box = rect(child);
      return { top: box.top, bottom: box.bottom, center: (box.top + box.bottom) / 2 };
    });
    const card = rect(item);
    return {
      card: { left: card.left, right: card.right, top: card.top, bottom: card.bottom, height: card.height },
      order: { left: order.left, right: order.right, top: order.top, bottom: order.bottom, height: order.height },
      thumb: { left: thumb.left, right: thumb.right, top: thumb.top, bottom: thumb.bottom },
      tags: { left: tags.left, right: tags.right, top: tags.top, bottom: tags.bottom, height: tags.height },
      metadata: { left: metadata.left, right: metadata.right, top: metadata.top, bottom: metadata.bottom },
      actions: { left: actions.left, right: actions.right, top: actions.top, bottom: actions.bottom, height: actions.height },
      metaCells,
      tagChildren
    };
  });

  assert.ok(metrics.order.bottom <= metrics.thumb.top + 1, 'order number should own the top row');
  assert.ok(metrics.order.left <= metrics.card.left + 11, 'order row should start at the card content edge');
  assert.ok(metrics.order.right >= metrics.card.right - 11, 'order row should span the card');
  for (const area of [metrics.tags, metrics.metadata, metrics.actions]) {
    assert.ok(area.left >= metrics.thumb.right - 1, 'status, metadata and actions should sit beside the thumbnail');
  }
  assert.ok(metrics.metadata.top - metrics.tags.bottom <= 3, 'status and metadata should use a compact gap');
  assert.ok(metrics.actions.top - metrics.metadata.bottom <= 3, 'metadata and actions should use a compact gap');
  assert.ok(metrics.tags.height <= 24, 'status row should stay on one line');
  assert.ok(
    Math.max(...metrics.tagChildren.map(child => child.center)) - Math.min(...metrics.tagChildren.map(child => child.center)) <= 1,
    'mode and device tags should be vertically aligned'
  );
  assert.match(metrics.metaCells[1].text, /^(\d+(?:\.\d+)?s|照片|Photo|写真)$/, 'duration cell should show seconds or photo type');
  assert.ok(metrics.metaCells[2].left - metrics.metaCells[1].right <= 8, 'duration and size should stay close together');
  assert.ok(metrics.actions.height <= 35, 'mobile action row should remain compact');
  const rightCenter = (metrics.tags.top + metrics.actions.bottom) / 2;
  const thumbCenter = (metrics.thumb.top + metrics.thumb.bottom) / 2;
  assert.ok(
    Math.abs(rightCenter - thumbCenter) <= 2,
    `thumbnail should be vertically centered beside the information stack: ${JSON.stringify(metrics)}`
  );
  const rightHeight = metrics.actions.bottom - metrics.tags.top;
  const thumbHeight = metrics.thumb.bottom - metrics.thumb.top;
  assert.ok(
    metrics.card.height <= metrics.order.height + Math.max(thumbHeight, rightHeight) + 26,
    'mobile card should not contain large vertical gaps'
  );
}

async function assertCompactMobileSearchToolbar(page) {
  const metrics = await page.locator('.search-row').evaluate(row => {
    const rect = element => element.getBoundingClientRect();
    const input = rect(row.querySelector('#keyword'));
    const filter = rect(row.querySelector('#filterButton'));
    const exportButton = rect(row.querySelector('#exportOrdersButton'));
    const rowRect = rect(row);
    return { input, filter, exportButton, row: rowRect };
  });
  assert.ok(metrics.input.bottom < metrics.filter.top, 'mobile search input should occupy its own row');
  assert.ok(Math.abs(metrics.filter.top - metrics.exportButton.top) <= 1,
    'mobile filter and export should share the second row');
  assert.ok(metrics.filter.width < metrics.exportButton.width,
    'mobile export button should receive more width than the compact filter button');
  assert.ok(metrics.filter.right < metrics.exportButton.left, 'mobile toolbar buttons should not overlap');
  for (const box of [metrics.input, metrics.filter, metrics.exportButton]) {
    assert.ok(box.left >= metrics.row.left - 1 && box.right <= metrics.row.right + 1,
      'mobile toolbar controls should stay inside the search row');
  }
}

async function assertToolbarButtonLabelsFit(page) {
  const metrics = await page.locator('#filterButton, #exportOrdersButton').evaluateAll(buttons =>
    buttons.map(button => ({
      label: button.innerText.trim(),
      clientWidth: button.clientWidth,
      scrollWidth: button.scrollWidth
    })));
  for (const button of metrics) {
    assert.ok(button.scrollWidth <= button.clientWidth + 1,
      `toolbar label should fit without clipping: ${JSON.stringify(button)}`);
  }
}

test('isolated Web server supports search, playback and clip editor entry', { skip: !baseUrl }, async () => {
  const executablePath = process.env.EPM_BROWSER_EXECUTABLE;
  assert.ok(executablePath, 'EPM_BROWSER_EXECUTABLE is required');
  const browser = await chromium.launch({ executablePath, headless: true });
  try {
    const context = await browser.newContext({ locale: 'zh-CN' });
    const page = await context.newPage();
    // 页面脚本未捕获异常必须直接失败：初始化中途抛错时，后面的列表/搜索都不会执行
    const pageErrors = [];
    let clipTimelineRequests = 0;
    page.on('pageerror', error => pageErrors.push(String(error)));
    page.on('request', request => {
      if (new URL(request.url()).pathname.endsWith('/clip/timeline')) clipTimelineRequests++;
    });
    await page.goto(baseUrl, { waitUntil: 'networkidle' });
    await assert.doesNotReject(() => page.getByRole('heading', { name: 'PackingProof 包裹留证' }).waitFor());
    await page.waitForFunction(() => /^第 \d+ \/ \d+ 页$/.test(
      document.querySelector('#resultsInfo')?.textContent?.trim() || ''));
    const productFeatures = await page.evaluate(() => window.__productFeatures);
    assert.equal(productFeatures.schemaVersion, 1);
    assert.equal(productFeatures.capabilities.mediaLibrary, true);
    assert.ok(productFeatures.routeGroups.includes('media-library'));
    const capabilityChrome = await page.evaluate(() => {
      const previous = {
        mobileApp: window.__productFeatures.capabilities.mobileApp,
        userscript: window.__productFeatures.capabilities.userscript,
        routeGroups: [...window.__productFeatures.routeGroups]
      };
      window.__productFeatures.capabilities.mobileApp = false;
      window.__productFeatures.capabilities.userscript = false;
      window.__productFeatures.routeGroups = window.__productFeatures.routeGroups
        .filter(group => group !== 'userscript');
      applyProductFeatureChrome();
      const hidden = {
        mobile: document.getElementById('mobileAppDownload')?.hidden,
        desktop: document.getElementById('desktopAppDownload')?.hidden,
        userscript: document.querySelector('.install-card')?.hidden
      };
      window.__productFeatures.capabilities.mobileApp = previous.mobileApp;
      window.__productFeatures.capabilities.userscript = previous.userscript;
      window.__productFeatures.routeGroups = previous.routeGroups;
      applyProductFeatureChrome();
      return hidden;
    });
    assert.deepEqual(capabilityChrome, {
      mobile: true,
      desktop: true,
      userscript: true
    });
    await captureScreenshot(page, 'web-desktop-1280');
    await assertMetadataOrderedAsTwoRows(page);

    // 存储盘在线时不得出现拔盘提示条
    assert.equal(await page.locator('#storageBanner').isVisible(), false);

    // 筛选面板：按钮呼出、条件即时生效、徽章与导出状态联动
    const filterButton = page.locator('#filterButton');
    const filterPanel = page.locator('#filterPanel');
    const exportButton = page.locator('#exportOrdersButton');
    assert.equal(await exportButton.isDisabled(), false);
    assert.equal(await filterPanel.isVisible(), false);
    await filterButton.click();
    await assert.doesNotReject(() => filterPanel.waitFor({ state: 'visible' }));
    assert.equal(await filterButton.getAttribute('aria-expanded'), 'true');
    const modeFilterResponse = page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.pathname === '/api/media'
        && url.searchParams.get('mode') === 'return'
        && response.ok();
    });
    await page.locator('#modeFilter').selectOption('return');
    await modeFilterResponse;
    await assert.doesNotReject(() => page.locator('#filterBadges .filter-badge').filter({ hasText: '退货' }).waitFor());
    assert.equal(await page.locator('#filterCount').innerText(), '1');
    await page.keyboard.press('Escape');
    assert.equal(await filterPanel.isVisible(), false);
    assert.equal(await filterButton.getAttribute('aria-expanded'), 'false');
    await filterButton.click();
    await page.locator('#clearFiltersButton').click();
    await assert.doesNotReject(() => page.locator('#filterBadges').waitFor({ state: 'hidden' }));
    assert.equal(await page.locator('#filterCount').isVisible(), false);
    await page.keyboard.press('Escape');

    await filterButton.click();
    const photoTypeResponse = page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.pathname === '/api/media'
        && url.searchParams.get('mediaType') === 'photo'
        && response.ok();
    });
    await page.locator('#mediaTypeFilter').selectOption('photo');
    const photoTypePayload = await (await photoTypeResponse).json();
    assert.ok(photoTypePayload.total > 0);
    assert.equal(photoTypePayload.videoTotal, 0);
    assert.ok(photoTypePayload.data.every(item => item.mediaType === 'photo'));
    await assert.doesNotReject(() => page.locator('#filterBadges .filter-badge').filter({ hasText: '照片' }).waitFor());
    assert.equal(await exportButton.isVisible(), false);
    await page.locator('#clearFiltersButton').click();
    await assert.doesNotReject(() => exportButton.waitFor({ state: 'visible' }));
    await page.keyboard.press('Escape');

    // 当前筛选没有结果时导出单号不可用
    const keywordInput = page.locator('#keyword');
    await keywordInput.fill('AUTO_WEB_NO_MATCH');
    await keywordInput.press('Enter');
    await page.waitForFunction(() => document.querySelector('#resultsInfo')?.textContent?.trim()
      === '没有找到匹配记录');
    assert.equal(await exportButton.isDisabled(), true);
    await keywordInput.fill('');
    await keywordInput.press('Enter');
    await page.waitForFunction(() => /^第 \d+ \/ \d+ 页$/.test(
      document.querySelector('#resultsInfo')?.textContent?.trim() || ''));

    const appDownloadButton = page.getByRole('button', { name: '下载 苹果/安卓版' });
    await appDownloadButton.click();
    await assert.doesNotReject(() => page.locator('#desktopAppDownloadPopover.open').waitFor());
    await waitForQr(page, '#desktopAndroidDownloadQr');
    await waitForQr(page, '#desktopIosDownloadQr');
    await assertDownloadActionsWithinCards(page);
    assert.match(
      await page.locator('#desktopAndroidDownloadOpen').getAttribute('href'),
      /gitee\.com\/PackingProof\/PackingProof-Mobile\/releases\/latest/
    );
    assert.match(
      await page.locator('#desktopIosDownloadOpen').getAttribute('href'),
      /testflight\.apple\.com\/join\//
    );
    assert.equal(await appDownloadButton.getAttribute('aria-expanded'), 'true');
    await page.keyboard.press('Escape');
    assert.equal(await appDownloadButton.getAttribute('aria-expanded'), 'false');

    const floatingPosition = await page.locator('#floatingTools').evaluate(element => {
      const rect = element.getBoundingClientRect();
      return { centerY: rect.top + rect.height / 2, viewportHeight: window.innerHeight };
    });
    assert.ok(floatingPosition.centerY > floatingPosition.viewportHeight * 0.6);
    assert.ok(floatingPosition.centerY < floatingPosition.viewportHeight - 150);

    const mobileConnectButton = page.getByRole('button', { name: '手机打开' });
    await assert.doesNotReject(() => mobileConnectButton.waitFor());
    await mobileConnectButton.click();
    await assert.doesNotReject(() => page.locator('#mobileConnectOverlay.active').waitFor());
    await waitForQr(page, '#mobileConnectQr');
    assert.equal(await page.locator('#mobileConnectUrl').inputValue(), `http://192.168.1.20:${new URL(baseUrl).port}`);
    await page.keyboard.press('Escape');
    await page.setViewportSize({ width: 811, height: 900 });
    assert.equal(await mobileConnectButton.isVisible(), false);
    await assert.doesNotReject(() => page.getByRole('link', { name: '下载手机 App' }).waitFor());
    assert.equal(await page.locator('#mobileConnectQr').isVisible(), false);
    assert.equal(await page.locator('#desktopAndroidDownloadQr').isVisible(), false);
    assert.equal(await page.locator('#desktopIosDownloadQr').isVisible(), false);
    await captureScreenshot(page, 'web-medium-811');
    assert.equal(
      await page.locator('#languageFloat').evaluate(element => element.parentElement?.classList.contains('top-actions')),
      true
    );
    const compactOverview = await page.locator('.overview').evaluate(overview => {
      const cards = overview.querySelectorAll('.summary-card');
      return {
        columns: getComputedStyle(overview).gridTemplateColumns.split(' ').length,
        storageDisplay: getComputedStyle(cards[2]).display,
        oldestNoteDisplay: getComputedStyle(document.querySelector('#oldestNote')).display,
        retentionNoteDisplay: getComputedStyle(document.querySelector('#retentionNote')).display
      };
    });
    assert.deepEqual(compactOverview, {
      columns: 2,
      storageDisplay: 'none',
      oldestNoteDisplay: 'none',
      retentionNoteDisplay: 'none'
    });
    await page.evaluate(() => {
      document.getElementById('pagination').innerHTML = '';
      renderPagination(10, 20);
    });
    // 窗口宽度变化会安排一次 requestAnimationFrame 分页重绘；等目标帧完成后再计数。
    await page.waitForFunction(
      () => document.querySelectorAll('#pagination .page-btn').length === 7
    );
    await page.setViewportSize({ width: 1280, height: 900 });

    await page.setViewportSize({ width: 920, height: 900 });
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(
      () => requestAnimationFrame(resolve))));
    await assertMetadataSharesMediumRow(page);
    await assertMediumActionLayout(page);

    await page.setViewportSize({ width: 669, height: 900 });
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(
      () => requestAnimationFrame(resolve))));
    await assertMetadataOrderedAsSingleRow(page);
    await captureScreenshot(page, 'web-narrow-669');
    await page.setViewportSize({ width: 1280, height: 900 });

    const androidContext = await browser.newContext({
      locale: 'zh-CN',
      userAgent: 'Mozilla/5.0 (Linux; Android 15; Mobile) AppleWebKit/537.36 Chrome/127 Mobile Safari/537.36'
    });
    const mobilePage = await androidContext.newPage();
    await mobilePage.setViewportSize({ width: 390, height: 844 });
    let mobileDownloadInfoRequests = 0;
    mobilePage.on('request', request => {
      if (new URL(request.url()).pathname === '/api/mobile-app-download') mobileDownloadInfoRequests++;
    });
    await mobilePage.goto(baseUrl, { waitUntil: 'networkidle' });
    await assertMetadataOrderedAsTwoRows(mobilePage);
    await assertCompactMobileVideoItemLayout(mobilePage);
    await assertCompactMobileSearchToolbar(mobilePage);
    await captureScreenshot(mobilePage, 'web-mobile-390');
    const androidDownload = mobilePage.getByRole('link', { name: '下载 Android App' });
    assert.equal(await androidDownload.isVisible(), true);
    assert.match(
      await androidDownload.getAttribute('href'),
      /gitee\.com\/PackingProof\/PackingProof-Mobile\/releases\/latest/
    );
    assert.equal(await mobilePage.locator('#desktopAndroidDownloadQr').isVisible(), false);
    assert.equal(mobileDownloadInfoRequests, 0);
    await mobilePage.evaluate(() => {
      document.getElementById('pagination').innerHTML = '';
      renderPagination(10, 20);
    });
    const mobilePageButtons = mobilePage.locator('#pagination .page-btn');
    assert.equal(await mobilePageButtons.count(), 5);
    assert.equal(await mobilePageButtons.first().innerText(), '上一页');
    assert.equal(await mobilePageButtons.last().innerText(), '下一页');
    const paginationBounds = await mobilePage.locator('#pagination').evaluate(element => ({
      scrollWidth: element.scrollWidth,
      clientWidth: element.clientWidth
    }));
    assert.ok(paginationBounds.scrollWidth <= paginationBounds.clientWidth);
    await mobilePage.close();
    await androidContext.close();

    const iosContext = await browser.newContext({
      locale: 'zh-CN',
      userAgent: 'Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Mobile/15E148 Safari/604.1'
    });
    const iosPage = await iosContext.newPage();
    await iosPage.setViewportSize({ width: 390, height: 844 });
    await iosPage.goto(baseUrl, { waitUntil: 'networkidle' });
    const iosDownload = iosPage.getByRole('link', { name: '加入 iOS 内测' });
    assert.equal(await iosDownload.isVisible(), true);
    assert.match(await iosDownload.getAttribute('href'), /testflight\.apple\.com\/join\//);
    assert.equal(await iosPage.evaluate(() => detectMobileAppPlatform(
      'Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15)',
      'MacIntel',
      5
    )), 'ios');
    assert.equal(await iosPage.evaluate(() => detectMobileAppPlatform(
      'Mozilla/5.0 (X11; Linux x86_64)',
      'Linux x86_64',
      0
    )), 'unknown');
    await iosContext.close();

    const search = page.getByPlaceholder('输入订单号或文件名搜索');
    await search.fill('AUTO_WEB_001');
    const searchResponse = page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.pathname === '/api/media'
        && url.searchParams.get('keyword') === 'AUTO_WEB_001'
        && response.ok();
    });
    await search.press('Enter');
    await searchResponse;
    await page.waitForFunction(() => /^第 \d+ \/ \d+ 页$/.test(
      document.querySelector('#resultsInfo')?.textContent?.trim() || ''));
    const article = page.locator('article').filter({ hasText: 'AUTO_WEB_001' });
    await assert.doesNotReject(() => article.waitFor());
    assert.match(await page.locator('#resultsInfo').innerText(), /^第 \d+ \/ \d+ 页$/);
    await assert.doesNotReject(() => article.locator('.photo-count-badge').waitFor());
    const photoToggle = article.locator('.photo-count-badge');
    assert.equal(await photoToggle.innerText(), '1 张照片');
    assert.equal(await article.locator('.photo-evidence-toggle').count(), 0);
    assert.equal(await photoToggle.evaluate(button => button.tagName), 'BUTTON');
    const evidence = article.locator('.video-photo-evidence');
    assert.equal(
      await photoToggle.getAttribute('aria-controls'),
      await evidence.getAttribute('id'));
    await photoToggle.focus();
    await photoToggle.press(' ');
    assert.equal(await photoToggle.getAttribute('aria-expanded'), 'true');
    const linkedPhotoRow = article.locator('.video-photo-row').first();
    await assert.doesNotReject(() => linkedPhotoRow.waitFor());
    assert.equal(
      await linkedPhotoRow.locator('.video-photo-thumb').evaluate(image =>
        getComputedStyle(image).objectFit),
      'contain');
    assert.equal(await linkedPhotoRow.locator('.video-photo-thumb').getAttribute('role'), 'button');
    assert.equal(await linkedPhotoRow.getByRole('button', { name: '下载' }).count(), 1);
    assert.equal(await linkedPhotoRow.getByRole('button', { name: '查看', exact: true }).count(), 0);
    await linkedPhotoRow.hover();
    await assert.doesNotReject(() => page.locator('#videoTip').waitFor({ state: 'visible' }));
    assert.match(await page.locator('#videoTip').innerText(), /1×1/);
    await captureScreenshot(page, 'web-linked-photo-expanded');

    await article.getByRole('button', { name: '播放', exact: true }).click();
    await assert.doesNotReject(() => page.locator('#playerOverlay.active').waitFor());
    assert.equal(await page.locator('.page').evaluate(element => element.inert), true);
    await page.waitForFunction(() => /\/api\/videos\/\d+\/play/.test(
      document.querySelector('#videoPlayer')?.getAttribute('src') || ''));
    const source = await page.locator('#videoPlayer').getAttribute('src');
    assert.match(source ?? '', /\/api\/videos\/\d+\/play/);
    await page.waitForFunction(() => document.querySelector('#playerTitle')?.textContent?.includes(
      'H.264 · 直接播放原片'));
    await page.waitForFunction(() => {
      const player = document.querySelector('#videoPlayer');
      return player?.readyState >= 2 && player?.paused === false;
    });
    await page.locator('#videoPlayer').press('Space');
    await page.waitForFunction(() => document.querySelector('#videoPlayer')?.paused === true);
    assert.equal(await page.locator('#playerOverlay').isVisible(), true);
    assert.equal(await page.locator('#videoPlayer').getAttribute('src'), source);
    await page.keyboard.press('Escape');
    assert.equal(await page.locator('.page').evaluate(element => element.inert), false);

    await article.getByRole('button', { name: '剪辑' }).click();
    await assert.doesNotReject(() => page.locator('#clipOverlay.active').waitFor());
    await page.waitForFunction(() => typeof clipState !== 'undefined' && clipState?.sourceReady === true);
    assert.equal(await page.locator('.page').evaluate(element => element.inert), true);
    assert.equal(
      await page.locator('#clipStartTime, #clipEndTime, #clipEstimateSize, #clipQualityButton').count(),
      0
    );
    assert.equal(await page.locator('#clipTitle').innerText(), '剪辑');
    assert.equal(await page.locator('#clipCloseBtn').isVisible(), true);
    assert.equal(await page.locator('#clipExportSubmitBtn').innerText(), '导出');
    assert.equal(await page.locator('#clipBottomDurationText').innerText(), '00:02');
    assert.equal(await page.locator('.clip-preview-duration, #clipDurationText').count(), 0);
    await page.waitForFunction(() => document.querySelectorAll('#clipFrameTrack .clip-frame.pending').length === 0);
    const initialPlayhead = await page.evaluate(() => clipState.playhead);
    await page.evaluate(() => document.querySelector('article button[aria-label="剪辑"]').focus());
    await page.keyboard.press('Space');
    await page.waitForFunction(() => clipState?.selectionPlaying === true);
    assert.ok(await page.evaluate(() => clipState.playhead) >= initialPlayhead - 0.08);
    assert.equal(await page.locator('#clipOverlay').isVisible(), true);
    await page.keyboard.press('Space');
    await page.waitForFunction(() => clipState?.selectionPlaying === false);
    const timelineRequestsBeforeSpace = clipTimelineRequests;
    await page.evaluate(() => seekClipSource(Math.min(1.1, Math.max(0, clipState.total - 0.3))));
    const playheadBeforeSpace = await page.evaluate(() => clipState.playhead);
    await page.locator('#clipPlayhead').focus();
    await page.keyboard.press('Space');
    await page.waitForFunction(() => clipState?.selectionPlaying === true);
    await page.waitForTimeout(300);
    assert.equal(clipTimelineRequests, timelineRequestsBeforeSpace);
    assert.ok(await page.evaluate(() => clipState.playhead) >= playheadBeforeSpace - 0.08);
    assert.equal(await page.locator('#clipError').isVisible(), false);
    await page.keyboard.press('Space');
    await page.waitForFunction(() => clipState?.selectionPlaying === false);
    await page.setViewportSize({ width: 1760, height: 1272 });
    await page.evaluate(() => applyClipSourceLayout(1920, 1080));
    const desktopClipGeometry = await page.locator('#clipOverlay').evaluate(overlay => {
      const dialog = overlay.querySelector('.clip-dialog').getBoundingClientRect();
      const body = overlay.querySelector('#clipEditorBody');
      const playButton = overlay.querySelector('#clipPlaySelectionBtn').getBoundingClientRect();
      const playIcon = overlay.querySelector('#clipPlaySelectionBtn .icon').getBoundingClientRect();
      return {
        dialogHeight: dialog.height,
        bodyClientHeight: body.clientHeight,
        bodyScrollHeight: body.scrollHeight,
        playIconWidth: playIcon.width,
        playCenterDelta: Math.abs((playButton.top + playButton.height / 2) - (playIcon.top + playIcon.height / 2)),
        durationOverlayCount: overlay.querySelectorAll('.clip-preview-duration, #clipDurationText').length
      };
    });
    assert.ok(desktopClipGeometry.dialogHeight > 820);
    assert.ok(desktopClipGeometry.bodyScrollHeight <= desktopClipGeometry.bodyClientHeight + 1);
    assert.ok(desktopClipGeometry.playIconWidth >= 19);
    assert.ok(desktopClipGeometry.playCenterDelta <= 1);
    assert.equal(desktopClipGeometry.durationOverlayCount, 0);
    await captureScreenshot(page, 'web-clip-desktop');
    await page.locator('#clipExportSubmitBtn').click();
    await assert.doesNotReject(() => page.locator('#clipQualityOverlay.active').waitFor());
    await page.waitForFunction(() => clipState?.qualityEditor?.sourceLoaded === true);
    assert.equal(await page.locator('#clipTargetSizeRow').isVisible(), true);
    assert.equal(await page.locator('#clipCodecSelect').isDisabled(), false);
    const smallTargetRange = await page.locator('#clipTargetSlider').evaluate(slider => ({
      min: Number(slider.min),
      max: Number(slider.max),
      step: Number(slider.step),
      value: Number(slider.value)
    }));
    assert.equal(smallTargetRange.min, 0.001);
    assert.ok(smallTargetRange.max < 1);
    assert.ok(Math.abs(smallTargetRange.value - smallTargetRange.max) <= smallTargetRange.step + 0.000001);
    assert.match(await page.locator('#clipTargetValue').innerText(), /^\d+KB$/);
    assert.equal(await page.locator('#clipTargetHint').innerText(), '100% · 原画质');
    await captureScreenshot(page, 'web-clip-quality-desktop');
    await page.locator('#clipQualityCancelBtn').click();
    assert.equal(await page.locator('#clipQualityOverlay').isVisible(), false);
    await page.setViewportSize({ width: 820, height: 1000 });
    assert.equal(await page.locator('.clip-preview-duration, #clipDurationText').count(), 0);
    await captureScreenshot(page, 'web-clip-medium-820');
    await page.evaluate(() => applyClipSourceLayout(1080, 1920));
    assert.equal(await page.locator('#clipMainPreview').getAttribute('data-orientation'), 'portrait');
    assert.equal(await page.locator('body').evaluate(element => element.classList.contains('clip-open')), true);
    await page.setViewportSize({ width: 390, height: 844 });
    const portraitClipGeometry = await page.locator('#clipOverlay').evaluate(overlay => {
      const preview = overlay.querySelector('#clipMainPreview').getBoundingClientRect();
      const actions = overlay.querySelector('.clip-actions').getBoundingClientRect();
      const actionButtons = overlay.querySelector('.clip-action-buttons').getBoundingClientRect();
      return {
        previewHeight: preview.height,
        previewWidth: preview.width,
        actionsTop: actions.top,
        actionsBottom: actions.bottom,
        durationOverlayCount: overlay.querySelectorAll('.clip-preview-duration, #clipDurationText').length,
        actionButtonsTop: actionButtons.top,
        actionButtonsBottom: actionButtons.bottom,
        viewportHeight: window.innerHeight
      };
    });
    assert.ok(portraitClipGeometry.previewHeight > 300);
    assert.ok(portraitClipGeometry.previewWidth <= 620);
    assert.ok(portraitClipGeometry.actionsTop >= 0);
    assert.ok(portraitClipGeometry.actionsBottom <= portraitClipGeometry.viewportHeight);
    assert.equal(portraitClipGeometry.durationOverlayCount, 0);
    assert.ok(portraitClipGeometry.actionButtonsBottom <= portraitClipGeometry.viewportHeight);
    await captureScreenshot(page, 'web-clip-mobile-390');
    await page.locator('#clipCloseBtn').click();
    assert.equal(await page.locator('body').evaluate(element => element.classList.contains('clip-open')), false);

    const videoId = await article.evaluate(element => videoTipData.get(element)?.id);
    assert.ok(Number.isInteger(videoId) && videoId > 0);
    await page.goto(
      `${baseUrl}?action=clip&videoId=${videoId}&orderId=AUTO_WEB_001&fileName=fixture.mp4&durationSec=2&videoCodec=h264`,
      { waitUntil: 'networkidle' }
    );
    await assert.doesNotReject(() => page.locator('#clipOverlay.active').waitFor());
    await page.waitForFunction(() => typeof clipState !== 'undefined' && clipState?.sourceReady === true);
    assert.equal(await page.evaluate(() => Number(clipState?.video?.id)), videoId);
    assert.equal(await page.evaluate(() => Number(clipState?.total)) > 0, true);
    await page.locator('#clipCloseBtn').click();
    assert.deepEqual(pageErrors, [], '页面不应有未捕获的脚本异常');
  } finally {
    await browser.close();
  }
});

test('Web UI follows browser language and persists an explicit override', { skip: !baseUrl }, async () => {
  const executablePath = process.env.EPM_BROWSER_EXECUTABLE;
  assert.ok(executablePath, 'EPM_BROWSER_EXECUTABLE is required');
  const browser = await chromium.launch({ executablePath, headless: true });
  try {
    const context = await browser.newContext({ locale: 'en-US' });
    const page = await context.newPage();
    const pageErrors = [];
    page.on('pageerror', error => pageErrors.push(String(error)));
    await page.addInitScript(() => {
      if (!localStorage.getItem('expressWebLanguage')) localStorage.setItem('expressWebLanguage', 'en-US');
    });
    await page.goto(baseUrl, { waitUntil: 'networkidle' });
    await assert.doesNotReject(() => page.getByRole('heading', { name: 'PackingProof package evidence' }).waitFor());
    assert.equal(await page.locator('html').getAttribute('lang'), 'en');
    assert.equal(await page.title(), 'PackingProof package evidence');
    await assertHeaderTitleNotTruncated(page);
    await page.setViewportSize({ width: 1000, height: 900 });
    await assertHeaderTitleNotTruncated(page);
    await page.setViewportSize({ width: 1280, height: 900 });
    // 本次新增的筛选与导出文案必须有英文，英文界面不能残留中文
    assert.equal(await page.locator('#keyword').getAttribute('placeholder'), 'Search by order number');
    assert.doesNotMatch(await page.locator('.toolbar').innerText(), /[\u3400-\u9fff]/);
    await page.locator('#filterButton').click();
    await assert.doesNotReject(() => page.locator('#filterPanel').waitFor({ state: 'visible' }));
    assert.doesNotMatch(await page.locator('#filterPanel').innerText(), /[\u3400-\u9fff]/);
    const filterOptions = await page.locator('#filterPanel select option').allInnerTexts();
    assert.ok(filterOptions.length > 0);
    assert.doesNotMatch(filterOptions.join(' '), /[\u3400-\u9fff]/);
    assert.equal(await page.locator('#filterButton').getAttribute('title'), 'Filter');
    await page.keyboard.press('Escape');
    assert.equal(await page.locator('#filterPanel').isVisible(), false);
    await page.locator('#compatSettingsButton').click();
    await assert.doesNotReject(() => page.locator('#compatSettingsMenu').filter({ hasText: 'Playback compatibility' }).waitFor());
    await assert.doesNotReject(() => page.locator('#compatSettingsMenu input[name="compatChoice"][value="transcode"]').waitFor());

    const search = page.getByPlaceholder('Search by order number');
    await search.fill('AUTO_WEB_001');
    const searchResponse = page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.pathname === '/api/media'
        && url.searchParams.get('keyword') === 'AUTO_WEB_001'
        && response.ok();
    });
    await search.press('Enter');
    await searchResponse;
    await page.waitForFunction(() => /^Page \d+ of \d+$/.test(
      document.querySelector('#resultsInfo')?.textContent?.trim() || ''));
    const article = page.locator('article').filter({ hasText: 'AUTO_WEB_001' });
    await assert.doesNotReject(() => article.waitFor());
    assert.match(await page.locator('#resultsInfo').innerText(), /^Page \d+ of \d+$/);

    await article.hover();
    await assert.doesNotReject(() => page.locator('#videoTip').waitFor({ state: 'visible' }));
    const tooltipLabels = await page.locator('#videoTip .video-tip-label').allInnerTexts();
    assert.ok(tooltipLabels.length > 0);
    assert.doesNotMatch(tooltipLabels.join(' '), /[\u3400-\u9fff]/);
    assert.ok(tooltipLabels.some(label => label === 'Tracking number' || label === 'Order number'));

    await assert.doesNotReject(() => article.getByRole('button', { name: 'Play', exact: true }).waitFor());
    await assert.doesNotReject(() => article.getByRole('button', { name: 'Download' }).waitFor());
    assert.doesNotMatch(await article.innerText(), /发货|退货|文件存在|文件丢失|播放|下载/);
    assert.equal(await page.locator('#startDate').getAttribute('type'), 'text');
    assert.equal(await page.locator('#startDate').getAttribute('placeholder'), 'YYYY-MM-DD');

    await page.evaluate(() => renderPagination(2, 3));
    await assert.doesNotReject(() => page.getByRole('button', { name: 'Previous' }).waitFor());
    await assert.doesNotReject(() => page.getByRole('button', { name: 'Next' }).waitFor());

    await page.evaluate(() => renderStorageOverview({}));
    assert.doesNotMatch(await page.locator('.overview').innerText(), /[\u3400-\u9fff]/);
    await page.evaluate(() => showExportProgress('正在准备导出', 2, 10));
    const exportProgressText = await page.locator('#exportProgress').innerText();
    assert.match(exportProgressText, /Preparing export/);
    assert.match(exportProgressText, /Processed 2 \/ 10/);
    assert.doesNotMatch(exportProgressText, /[\u3400-\u9fff]/);
    for (const [message, expected] of [
      ['正在读取录像记录', 'Reading recordings'],
      ['正在整理单号数据', 'Organizing tracking numbers'],
      ['正在生成 Excel 文件', 'Creating the Excel file'],
      ['正在完成文件', 'Finalizing the file']
    ]) {
      await page.evaluate(source => showExportProgress(source, 2, 10), message);
      const stageText = await page.locator('#exportProgress').innerText();
      assert.match(stageText, new RegExp(expected));
      assert.doesNotMatch(stageText, /[\u3400-\u9fff]/);
    }
    await captureScreenshot(page, 'web-export-progress-en');
    await page.evaluate(() => hideExportProgress());

    await article.getByRole('button', { name: 'Clip', exact: true }).click();
    await assert.doesNotReject(() => page.locator('#clipOverlay.active').waitFor());
    assert.doesNotMatch(await page.locator('#clipOverlay').innerText(), /[\u3400-\u9fff]/);
    await page.locator('#clipExportSubmitBtn').click();
    await assert.doesNotReject(() => page.locator('#clipQualityOverlay.active').waitFor());
    assert.equal(await page.locator('#clipOverlay').evaluate(element => element.inert), true);
    assert.equal(await page.locator('[data-quality-mode]').count(), 0);
    await page.waitForFunction(() => document.querySelector('#clipQualityCompleteBtn')?.disabled === false);
    await page.waitForFunction(() => clipState?.qualityEditor?.sourceLoaded === true);
    assert.equal(await page.locator('#clipTargetSizeRow').isVisible(), true);
    assert.equal(await page.locator('#clipCodecSelect').isDisabled(), false);
    assert.equal(await page.locator('#clipTargetHint').innerText(), '100% · Original quality');
    await page.locator('#clipCodecSelect').selectOption('h265');
    await page.waitForFunction(() => document.querySelector('#clipTargetHint')?.textContent?.includes('100% · H.265'));
    assert.equal(await page.locator('#clipQualityCompleteBtn').isDisabled(), false);
    await page.locator('#clipCodecSelect').selectOption('h264');
    await page.evaluate(() => {
      clipState.qualityEditor.sourceBytes = 10 * 1048576;
      const slider = document.getElementById('clipTargetSlider');
      slider.max = '10';
      slider.value = '10';
      slider.dispatchEvent(new Event('input', { bubbles: true }));
    });
    assert.equal(await page.locator('#clipTargetSizeRow').isVisible(), true);
    const originalTarget = await page.locator('#clipTargetSlider').evaluate(slider => ({
      value: Number(slider.value),
      max: Number(slider.max)
    }));
    assert.ok(Math.abs(originalTarget.value - originalTarget.max) < 0.11);
    assert.equal(await page.locator('#clipCodecSelect').isDisabled(), false);
    assert.match(await page.locator('#clipTargetHint').innerText(), /^100% · Original quality$/);
    assert.deepEqual(
      await page.evaluate(() => [
        normalizeSourceCodec('h.264'),
        normalizeSourceCodec('H.265'),
        normalizeSourceCodec('av01')
      ]),
      ['h264', 'h265', 'av1']
    );
    await page.locator('#clipCodecSelect').selectOption('h265');
    await page.waitForFunction(() => clipState?.qualityEditor?.mode === 'compressed');
    assert.match(await page.locator('#clipTargetHint').innerText(), /^100% · H\.265$/);
    await page.locator('#clipCodecSelect').selectOption('h264');
    await page.waitForFunction(() => clipState?.qualityEditor?.mode === 'original');
    await page.evaluate(() => {
      const slider = document.getElementById('clipTargetSlider');
      slider.value = '3';
      slider.dispatchEvent(new Event('input', { bubbles: true }));
    });
    await page.waitForFunction(() => document.querySelector('#clipCodecSelect')?.disabled === false);
    assert.doesNotMatch(await page.locator('#clipQualityOverlay').innerText(), /[\u3400-\u9fff]/);
    await page.locator('#clipTargetSlider').evaluate(slider => {
      slider.value = slider.max;
      slider.dispatchEvent(new Event('input', { bubbles: true }));
    });
    assert.equal(await page.locator('#clipCodecSelect').isDisabled(), false);
    assert.equal(await page.evaluate(() => clipState?.qualityEditor?.mode), 'original');
    await page.evaluate(() => {
      clipState.downloadUrl = '/api/clips/stale.mp4';
      text('clipExportSubmitText', '重新下载');
      window.__clipSubmitCalls = 0;
      submitConfiguredClip = () => { window.__clipSubmitCalls += 1; };
    });
    assert.equal(await page.locator('#clipQualityCompleteBtn').innerText(), 'Create and download');
    await page.locator('#clipQualityCompleteBtn').click();
    assert.equal(await page.locator('#clipQualityOverlay').isVisible(), false);
    assert.equal(await page.locator('#clipOverlay').evaluate(element => element.inert), false);
    assert.equal(await page.evaluate(() => clipState.downloadUrl), '');
    assert.equal(await page.evaluate(() => window.__clipSubmitCalls), 1);
    assert.equal(await page.locator('#clipExportSubmitText').innerText(), 'Export');
    await page.locator('#clipCancelBtn').click();

    await search.fill('AUTO_WEB_NO_MATCH_EN');
    await search.press('Enter');
    await page.waitForFunction(() => document.querySelector('#resultsInfo')?.textContent?.trim()
      === 'No matching recordings');
    assert.doesNotMatch(
      await page.locator('#videoList').innerText(),
      /[\u3400-\u9fff]/);
    await search.fill('');
    await search.press('Enter');
    await page.waitForFunction(() => /^Page \d+ of \d+$/.test(
      document.querySelector('#resultsInfo')?.textContent?.trim() || ''));

    await page.goto(`${baseUrl.replace(/\/$/, '')}/kuaidizs-install-guide`, { waitUntil: 'networkidle' });
    const guideText = await page.locator('.steps').innerText();
    assert.doesNotMatch(guideText, /[\u3400-\u9fff]/);

    await page.goto(baseUrl, { waitUntil: 'networkidle' });
    await page.getByRole('button', { name: 'Display language' }).click();
    const simplifiedChinese = page.getByRole('menuitemradio', { name: '简体中文' });
    await assert.doesNotReject(() => simplifiedChinese.waitFor());
    await Promise.all([
      page.waitForNavigation({ waitUntil: 'networkidle' }),
      simplifiedChinese.click()
    ]);
    await assert.doesNotReject(() => page.getByRole('heading', { name: 'PackingProof 包裹留证' }).waitFor());
    assert.equal(await page.evaluate(() => localStorage.getItem('expressWebLanguage')), 'zh-Hans');
    assert.deepEqual(pageErrors, [], '页面不应有未捕获的脚本异常');
  } finally {
    await browser.close();
  }
});

// 日语界面必须真的把录像列表加载出来（不能只翻文案）：列表停在加载中就是网页脚本初始化失败。
test('Web UI loads the recording list in Japanese', { skip: !baseUrl }, async () => {
  const executablePath = process.env.EPM_BROWSER_EXECUTABLE;
  assert.ok(executablePath, 'EPM_BROWSER_EXECUTABLE is required');
  const browser = await chromium.launch({ executablePath, headless: true });
  try {
    const context = await browser.newContext({ locale: 'ja-JP' });
    const page = await context.newPage();
    const pageErrors = [];
    page.on('pageerror', error => pageErrors.push(String(error)));
    await page.addInitScript(() => {
      if (!localStorage.getItem('expressWebLanguage')) localStorage.setItem('expressWebLanguage', 'ja-JP');
    });
    await page.goto(baseUrl, { waitUntil: 'networkidle' });
    await assert.doesNotReject(() => page.getByRole('heading', { name: 'PackingProof 荷物の証跡' }).waitFor());
    assert.equal(await page.locator('html').getAttribute('lang'), 'ja');
    assert.equal(await page.title(), 'PackingProof 荷物の証跡');
    await assertHeaderTitleNotTruncated(page);
    await page.setViewportSize({ width: 1000, height: 900 });
    await assertHeaderTitleNotTruncated(page);
    await page.setViewportSize({ width: 1280, height: 900 });
    await page.locator('#desktopAppDownloadButton').click();
    await assert.doesNotReject(() => page.locator('#desktopAppDownloadPopover.open').waitFor());
    await assertDownloadActionsWithinCards(page);
    await page.keyboard.press('Escape');

    const search = page.getByPlaceholder('注文番号またはファイル名で検索');
    await search.fill('AUTO_WEB_001');
    const searchResponse = page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.pathname === '/api/media'
        && url.searchParams.get('keyword') === 'AUTO_WEB_001'
        && response.ok();
    });
    await search.press('Enter');
    await searchResponse;
    await page.waitForFunction(() => /^\d+ ページ中 \d+ ページ$/.test(
      document.querySelector('#resultsInfo')?.textContent?.trim() || ''));

    const article = page.locator('article').filter({ hasText: 'AUTO_WEB_001' });
    await assert.doesNotReject(() => article.waitFor());
    await article.hover();
    await assert.doesNotReject(() => page.locator('#videoTip').waitFor({ state: 'visible' }));
    assert.doesNotMatch(
      (await page.locator('#videoTip .video-tip-label').allInnerTexts()).join(' '),
      /货|删|录/);
    await assert.doesNotReject(() => article.getByRole('button', { name: '再生', exact: true }).waitFor());
    await assert.doesNotReject(() => article.getByRole('button', { name: 'ダウンロード' }).waitFor());
    assert.equal(await page.locator('#filterButton').getAttribute('title'), '絞り込み');
    // 简体中文独有的字（货/删/录）不应残留在日语界面里
    assert.doesNotMatch(await page.locator('.toolbar').innerText(), /货|删|录/);
    for (const [message, expected] of [
      ['正在准备导出', 'エクスポートを準備中'],
      ['正在读取录像记录', '録画記録を読み込み中'],
      ['正在整理单号数据', '送り状番号を整理中'],
      ['正在生成 Excel 文件', 'Excel ファイルを作成中'],
      ['正在完成文件', 'ファイルを仕上げています']
    ]) {
      await page.evaluate(source => showExportProgress(source, 2, 10), message);
      const stageText = await page.locator('#exportProgress').innerText();
      assert.match(stageText, new RegExp(expected));
      assert.doesNotMatch(stageText, /货|删|录/);
    }
    await captureScreenshot(page, 'web-export-progress-ja');
    await page.evaluate(() => hideExportProgress());
    await page.setViewportSize({ width: 437, height: 900 });
    await assertCompactMobileSearchToolbar(page);
    await assertToolbarButtonLabelsFit(page);
    assert.deepEqual(pageErrors, [], '页面不应有未捕获的脚本异常');
  } finally {
    await browser.close();
  }
});

test('photo evidence library renders across desktop and mobile widths', { skip: !baseUrl }, async () => {
  const executablePath = process.env.EPM_BROWSER_EXECUTABLE;
  assert.ok(executablePath, 'EPM_BROWSER_EXECUTABLE is required');
  const browser = await chromium.launch({ executablePath, headless: true });
  try {
    const context = await browser.newContext({ locale: 'zh-CN' });
    const page = await context.newPage();
    const pageErrors = [];
    page.on('pageerror', error => pageErrors.push(String(error)));
    await page.goto(baseUrl, { waitUntil: 'networkidle' });
    const features = await page.evaluate(() => window.__productFeatures);
    assert.equal(features.capabilities.photoCapture, true);
    assert.ok(features.routeGroups.includes('photos'));
    assert.equal(await page.locator('#photoPanel, #photoList, #photoKeyword, .photo-toolbar').count(), 0);
    const photoItem = page.locator('article.video-item').filter({ hasText: 'AUTO_PHOTO_001' });
    await assert.doesNotReject(() => photoItem.waitFor());
    assert.match(await page.locator('#resultsInfo').innerText(), /^第 \d+ \/ \d+ 页$/);
    await page.waitForFunction(() => {
      const image = [...document.querySelectorAll('article.video-item')]
        .find(item => item.textContent.includes('AUTO_PHOTO_001'))
        ?.querySelector('.video-thumb');
      return !!image && image.complete && image.naturalWidth > 0;
    });
    assert.equal(
      await photoItem.getByRole('button', { name: '删除' }).count(),
      0);
    const photoListResponse = await page.request.get(`${baseUrl}api/photos?standalone=1&pageSize=10`);
    assert.equal(photoListResponse.ok(), true);
    const photoListData = await photoListResponse.json();
    const standalonePhotoId = photoListData.photos[0].id;
    const forbiddenDelete = await page.request.delete(`${baseUrl}api/photos/${standalonePhotoId}`);
    assert.ok([403, 404, 405].includes(forbiddenDelete.status()), `web photo delete returned ${forbiddenDelete.status()}`);
    assert.equal(
      (await page.request.get(`${baseUrl}api/photos/${standalonePhotoId}/thumbnail`)).ok(),
      true);
    const photoDownload = await page.request.get(
      `${baseUrl}api/photos/${standalonePhotoId}/download`);
    assert.equal(photoDownload.ok(), true);
    assert.match(
      photoDownload.headers()['content-disposition'] || '',
      /filename\*=UTF-8''Photo_.+_(Ship|Return)\.jpg/);
    assert.equal(await photoItem.getByRole('button', { name: '下载' }).count(), 1);
    await captureScreenshot(page, 'web-photos-desktop');

    const photoSearch = page.locator('#keyword');
    const responsePromise = page.waitForResponse(response => {
      const url = new URL(response.url());
      return url.pathname === '/api/media'
        && url.searchParams.get('keyword') === 'AUTO_PHOTO_001'
        && response.ok();
    });
    await photoSearch.fill('AUTO_PHOTO_001');
    await responsePromise;
    await assert.doesNotReject(() => page.locator('article.video-item').filter({ hasText: 'AUTO_PHOTO_001' }).waitFor());

    await page.setViewportSize({ width: 390, height: 844 });
    await captureScreenshot(page, 'web-photos-mobile');
    await assertCompactMobileVideoItemLayout(page);
    await assertCompactMobileSearchToolbar(page);
    assert.deepEqual(pageErrors, [], '照片库页面不应有未捕获的脚本异常');
  } finally {
    await browser.close();
  }
});
