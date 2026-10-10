import { spawn } from 'node:child_process';
import { createServer } from 'node:net';
import { mkdir, writeFile } from 'node:fs/promises';
import { fileURLToPath } from 'node:url';
import { join } from 'node:path';
import { randomUUID } from 'node:crypto';

const root = fileURLToPath(new URL('../', import.meta.url));
const output = join(root, 'output/playwright/service-e2e');
const project = `sentinel-e2e-${randomUUID().slice(0, 8)}`;
const compose = ['compose', '-p', project, '-f', join(root, 'deploy/docker-compose.e2e.yml')];
async function freePort() {
  const server = createServer();
  await new Promise(resolve => server.listen(0, '127.0.0.1', resolve));
  const port = server.address().port;
  await new Promise(resolve => server.close(resolve));
  return port;
}
const environment = { ...process.env, E2E_WEB_PORT: String(await freePort()), E2E_AI_PORT: String(await freePort()), E2E_COMPOSE_PROJECT: project };
environment.E2E_BASE_URL = `http://127.0.0.1:${environment.E2E_WEB_PORT}`;
environment.E2E_AI_URL = `http://127.0.0.1:${environment.E2E_AI_PORT}`;

function execute(command, args, { capture = false, cwd = root } = {}) {
  return new Promise((resolve, reject) => {
    const child = spawn(command, args, { cwd, env: environment, stdio: capture ? ['ignore', 'pipe', 'pipe'] : 'inherit' });
    let text = '';
    if (capture) {
      child.stdout.on('data', chunk => text += chunk);
      child.stderr.on('data', chunk => text += chunk);
    }
    child.on('error', reject);
    child.on('exit', code => code === 0 ? resolve(text) : reject(new Error(`${command} exited ${code}\n${text}`)));
  });
}

async function waitFor(url) {
  const deadline = Date.now() + 120000;
  while (Date.now() < deadline) {
    try { if ((await fetch(url, { signal: AbortSignal.timeout(2000) })).ok) return; } catch {}
    await new Promise(resolve => setTimeout(resolve, 500));
  }
  throw new Error(`Service did not become ready: ${url}`);
}

await mkdir(output, { recursive: true });
try {
  await execute('docker', ['info'], { capture: true });
  await execute('npm', ['run', 'build'], { cwd: join(root, 'browser-extension') });
  await execute('docker', [...compose, 'up', '--build', '-d']);
  await waitFor(`${environment.E2E_BASE_URL}/health`);
  await waitFor(`${environment.E2E_BASE_URL}/login`);
  await execute(process.execPath, [join(root, 'frontend/node_modules/@playwright/test/cli.js'),
    'test', '--config', join(root, 'frontend/playwright.service.config.ts')], { cwd: join(root, 'frontend') });
} catch (error) {
  console.error(error.message);
  process.exitCode = 1;
} finally {
  try { await writeFile(join(output, 'containers.log'), await execute('docker', [...compose, 'logs', '--no-color'], { capture: true })); } catch {}
  await execute('docker', [...compose, 'down', '--volumes', '--remove-orphans']);
}
