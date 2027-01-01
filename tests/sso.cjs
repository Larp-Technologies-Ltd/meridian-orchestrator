// Disposable Keycloak and loopback-only browser callbacks. No live accounts or external APIs.
const { chromium } = require('playwright-core');
const { execFileSync } = require('node:child_process');
const { randomBytes, createHash } = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const assert = require('node:assert/strict');
const http = require('node:http');
const docker = (...args) => execFileSync('docker', args, { encoding: 'utf8' }).trim();
const nonce = () => randomBytes(32).toString('base64url');

async function run() {
  const realm = require('../deploy/auth/meridian-realm.json');
  assert.equal(realm.registrationAllowed, true);
  assert.equal(realm.sslRequired, 'all');
  const sites = realm.clients.filter(client => client.publicClient);
  assert.deepEqual(sites.map(c => c.clientId).sort(), ['meridian-hygiene', 'meridian-law', 'meridian-tech']);
  assert.equal(realm.clients.find(c => c.clientId === 'meridian-auth-automation')?.standardFlowEnabled, false);
  realm.sslRequired = 'none'; // This copy runs on a private, ephemeral HTTP port.
  const password = nonce();
  const adminPassword = nonce();
  const callbackServer = http.createServer((_, response) => response.end('callback'));
  await new Promise(resolve => callbackServer.listen(0, '127.0.0.1', resolve));
  callbackServer.unref();
  const callbackOrigin = `http://127.0.0.1:${callbackServer.address().port}`;
  for (const client of sites) {
    assert.equal(client.attributes['pkce.code.challenge.method'], 'S256');
    assert.equal(client.directAccessGrantsEnabled, false);
    client.redirectUris = [`${callbackOrigin}/${client.clientId}/callback`];
    client.webOrigins = [callbackOrigin];
  }
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'meridian-sso-'));
  let id, browser;
  try {
    const file = path.join(tmp, 'meridian-realm.json');
    fs.writeFileSync(file, JSON.stringify(realm), { mode: 0o644 });
    id = docker('create', '-p', '127.0.0.1::8080', '-v', `${file}:/opt/keycloak/data/import/meridian-realm.json:ro`,
      '-v', `${path.resolve(__dirname, '../deploy/auth/themes/meridian')}:/opt/keycloak/themes/meridian:ro`,
      '-e', 'KC_BOOTSTRAP_ADMIN_USERNAME=bootstrap', '-e', `KC_BOOTSTRAP_ADMIN_PASSWORD=${adminPassword}`,
      'quay.io/keycloak/keycloak:26.8.4',
      'start-dev', '--import-realm');
    docker('start', id);
    const host = 'http://' + docker('port', id, '8080/tcp');
    assert.match(host, /^http:\/\/127\.0\.0\.1:\d+$/);
    const issuer = `${host}/realms/meridian`;
    const base = `${issuer}/protocol/openid-connect`;
    const deadline = Date.now() + 90000;
    while (true) {
      const res = await fetch(`${issuer}/.well-known/openid-configuration`,
        { signal: AbortSignal.timeout(2000) }).catch(() => null);
      if (res?.ok) break;
      if (Date.now() > deadline || docker('inspect', '-f', '{{.State.Running}}', id) !== 'true')
        throw new Error('Disposable Keycloak failed to start');
      await new Promise(resolve => setTimeout(resolve, 500));
    }
    execFileSync('python3', ['-B', '-c', `
import sys, json, registration, kcadmin
base = sys.argv[1]
token = json.loads(kcadmin.request('/realms/master/protocol/openid-connect/token',
    dict(client_id='admin-cli', grant_type='password', username='bootstrap',
         password=sys.stdin.read()), base=base))['access_token']
registration.apply(token, base)
`, host], { cwd: path.join(__dirname, '../deploy/auth'), input: adminPassword });
    browser = await chromium.launch({ executablePath: process.env.CHROMIUM || '/usr/bin/chromium' });
    const page = await browser.newPage();
    await page.route('**/*', route => {
      const origin = new URL(route.request().url()).origin;
      if (origin === host || origin === callbackOrigin) return route.continue();
      return route.abort();
    });
    let owner;
    for (const client of sites) {
      const client_id = client.clientId;
      const redirect_uri = client.redirectUris[0];
      const state = nonce(), code_verifier = nonce();
      const query = new URLSearchParams({ client_id, redirect_uri, state, scope: 'openid',
        response_type: 'code', code_challenge_method: 'S256',
        code_challenge: createHash('sha256').update(code_verifier).digest('base64url') });
      if (owner) query.set('prompt', 'none');
      if (!owner) {
        for (const [lang, title] of [['ru', 'Вход в Meridian'], ['uk', 'Вхід у Meridian']]) {
          await page.goto(`${base}/auth?${query}&ui_locales=${lang}`);
          const heading = await page.locator('#kc-page-title').innerText();
          assert.ok(heading.includes(title), `${lang} login: ${heading}`);
          await page.locator('[data-password-toggle]').click();
          assert.equal(await page.locator('#password').getAttribute('type'), 'text');
        }
        query.set('ui_locales', 'en');
      }
      await page.goto(`${base}/auth?${query}`);
      if (!owner) {
        assert.equal(await page.locator('#kc-header-wrapper').innerText(), 'Meridian');
        assert.equal(await page.locator('#kc-login').evaluate(el => getComputedStyle(el).backgroundColor), 'rgb(29, 78, 216)');
        if (process.env.PREVIEW_DIR) await page.screenshot({path: path.join(process.env.PREVIEW_DIR, 'login.png'), fullPage: true});
        await page.setViewportSize({width: 360, height: 760});
        await page.emulateMedia({colorScheme: 'dark'});
        assert.match(await page.locator('#kc-page-title').innerText(), /One account for Law, Tech and Hygiene/);
        await page.locator('#kc-registration a').click({timeout: 5000});
        if (process.env.PREVIEW_DIR) await page.screenshot({path: path.join(process.env.PREVIEW_DIR, 'register.png'), fullPage: true});
        assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
        assert.equal(await page.locator('#kc-register-form [type=submit]').evaluate(el => getComputedStyle(el).backgroundColor), 'rgb(79, 216, 176)');
        assert.match(await page.locator('#kc-page-title').innerText(), /Already use one of these sites/);
        await page.locator('#username').fill('synthetic');
        await page.locator('#password').fill(password);
        await page.locator('#password-confirm').fill(password);
        await page.locator('#kc-register-form [type=submit]').click({timeout: 5000});
      }
      await page.waitForURL(url => url.origin + url.pathname === redirect_uri, { timeout: 10000 })
        .catch(async () => { throw new Error(`${client_id}: ${new URL(page.url()).pathname}: ${await page.title()}`); });
      const callback = new URL(page.url()).searchParams;
      assert.equal(callback.get('state'), state);
      assert.ok(callback.has('code'), `SSO failed: ${callback.get('error')}`);
      const response = await fetch(`${base}/token`, { method: 'POST', body: new URLSearchParams({
        grant_type: 'authorization_code', code: callback.get('code'), client_id, redirect_uri, code_verifier }) });
      assert.equal(response.status, 200);
      const { access_token } = await response.json();
      const claims = JSON.parse(Buffer.from(access_token.split('.')[1], 'base64url'));
      assert.equal(claims.iss, issuer);
      assert.equal(claims.azp, client_id);
      assert.ok(claims.sub);
      owner ??= claims.sub;
      assert.equal(claims.sub, owner);
      const audiences = [claims.aud].flat();
      assert.ok(audiences.includes(client_id.slice('meridian-'.length) + '-api'));
      if (client_id !== 'meridian-law') {
        assert.ok(audiences.includes('meridian-consents'));
        assert.ok(!audiences.includes('law-api'));
      }
      console.log('PASS Authorization Code + PKCE:', client_id);
    }
  } finally {
    callbackServer.close();
    await browser?.close();
    fs.rmSync(tmp, { recursive: true, force: true });
    if (id) docker('rm', '-fv', id);
  }
}
run().catch(error => { console.error(error.message.split('\n')[0]); process.exitCode = 1; });
