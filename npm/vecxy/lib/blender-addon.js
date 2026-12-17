import { spawnSync } from 'node:child_process';
import { cpSync, existsSync, mkdirSync, mkdtempSync, readdirSync, renameSync, rmSync, statSync } from 'node:fs';
import { join, resolve } from 'node:path';
import { platform } from 'node:os';

export function findBlender(explicit, env = process.env, os = platform()) {
  if (explicit) {
    const path = resolve(explicit);
    if (!existsSync(path) || !statSync(path).isFile()) throw new Error(`Blender executable not found: ${path}`);
    return path;
  }
  if (env.VECXY_BLENDER) return findBlender(env.VECXY_BLENDER, {}, os);
  const probe = spawnSync('blender', ['--version'], { encoding: 'utf8', windowsHide: true });
  if (probe.status === 0) return 'blender';
  const candidates = [];
  if (os === 'win32') {
    for (const root of [env.ProgramFiles, env['ProgramFiles(x86)'], env.LOCALAPPDATA]) {
      if (!root) continue;
      const foundation = join(root, 'Blender Foundation');
      if (!existsSync(foundation)) continue;
      for (const entry of readdirSync(foundation).sort((a, b) => b.localeCompare(a, undefined, { numeric: true })))
        candidates.push(join(foundation, entry, 'blender.exe'));
    }
  } else if (os === 'darwin') candidates.push('/Applications/Blender.app/Contents/MacOS/Blender');
  const blender = candidates.find(path => existsSync(path) && statSync(path).isFile());
  if (!blender) throw new Error('Blender not found. Use vecxy blender update --blender "path/to/blender.exe".');
  return blender;
}

function runBlender(executable, code, run) {
  const result = run(executable, ['--background', '--python-exit-code', '1', '--python-expr', code],
    { encoding: 'utf8', windowsHide: true, maxBuffer: 8 * 1024 * 1024 });
  if (result.error || result.status !== 0)
    throw new Error(`Blender addon setup failed: ${result.error?.message || result.stderr || result.stdout || result.status}`);
  return result.stdout;
}

export function updateBlenderAddon({ engine, blender, run = spawnSync }) {
  const source = join(engine, 'tools', 'Blender', 'vecxy_usd');
  if (!existsSync(join(source, '__init__.py'))) throw new Error(`Vecxy addon not found in checkout: ${source}`);
  const output = runBlender(blender,
    "import bpy,json; print('VECXY_BLENDER_INFO='+json.dumps({'version':list(bpy.app.version[:2]),'addons':bpy.utils.user_resource('SCRIPTS',path='addons',create=True)}))", run);
  const marker = output.split(/\r?\n/).find(line => line.startsWith('VECXY_BLENDER_INFO='));
  if (!marker) throw new Error('Blender did not report its user addon directory.');
  const info = JSON.parse(marker.slice('VECXY_BLENDER_INFO='.length));
  if (!Array.isArray(info.version) || info.version[0] < 5 || !info.addons || typeof info.addons !== 'string')
    throw new Error('Vecxy character authoring requires Blender 5 or newer.');
  const addons = resolve(info.addons);
  const target = join(addons, 'vecxy_usd');
  if (target === resolve(source)) throw new Error('Blender addon directory points to the source checkout. Choose a separate user configuration.');
  mkdirSync(addons, { recursive: true });
  const temporary = mkdtempSync(join(addons, '.vecxy-install-'));
  const prepared = join(temporary, 'vecxy_usd');
  const backup = join(temporary, 'previous');
  let replaced = false;
  try {
    cpSync(source, prepared, { recursive: true, filter: path => !['__pycache__', '.git'].includes(path.split(/[\\/]/).at(-1)) && !/\.py[co]$/i.test(path) });
    if (existsSync(target)) renameSync(target, backup);
    renameSync(prepared, target);
    replaced = true;
    // Load the existing preferences; factory-startup would erase other enabled addons.
    runBlender(blender,
      "import bpy; result=bpy.ops.preferences.addon_enable(module='vecxy_usd'); assert 'FINISHED' in result, result; result=bpy.ops.wm.save_userpref(); assert 'FINISHED' in result, result; print('VECXY_ADDON_ENABLED')", run);
    return { target, version: info.version.join('.'), source };
  } catch (error) {
    if (replaced) rmSync(target, { recursive: true, force: true });
    if (existsSync(backup)) renameSync(backup, target);
    throw error;
  } finally { rmSync(temporary, { recursive: true, force: true }); }
}
