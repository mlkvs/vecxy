import test from 'node:test';
import assert from 'node:assert/strict';
import { mkdtempSync, mkdirSync, writeFileSync, readFileSync, existsSync, readdirSync, rmSync } from 'node:fs';
import { join } from 'node:path';
import { tmpdir } from 'node:os';
import { updateBlenderAddon, findBlender } from '../lib/blender-addon.js';

function fixture(t) {
  const root = mkdtempSync(join(tmpdir(), 'vecxy blender '));
  t.after(() => rmSync(root, { recursive: true, force: true }));
  const engine = join(root, 'engine checkout');
  const source = join(engine, 'tools', 'Blender', 'vecxy_usd');
  const addons = join(root, 'Blender 5.2 user', 'scripts', 'addons');
  mkdirSync(source, { recursive: true });
  writeFileSync(join(source, '__init__.py'), 'repository version');
  mkdirSync(join(source, '__pycache__'));
  writeFileSync(join(source, '__pycache__', 'ignored.pyc'), 'cache');
  return { root, engine, source, addons };
}

test('install and update use checkout contents, enable the addon, and remove stale files', t => {
  const { engine, source, addons } = fixture(t);
  const calls = [];
  const run = (binary, args) => {
    calls.push({ binary, args });
    assert.equal(binary, 'C:\\Program Files\\Blender Foundation\\Blender 5.2\\blender.exe');
    if (args.at(-1).includes('VECXY_BLENDER_INFO'))
      return { status: 0, stdout: 'Blender\nVECXY_BLENDER_INFO=' + JSON.stringify({ version: [5, 2], addons }) };
    assert.equal(readFileSync(join(addons, 'vecxy_usd', '__init__.py'), 'utf8'), readFileSync(join(source, '__init__.py'), 'utf8'));
    assert(!args.includes('--factory-startup'), 'existing preferences are retained');
    return { status: 0, stdout: 'VECXY_ADDON_ENABLED' };
  };
  const blender = 'C:\\Program Files\\Blender Foundation\\Blender 5.2\\blender.exe';
  const first = updateBlenderAddon({ engine, blender, run });
  assert.equal(first.version, '5.2');
  assert(!existsSync(join(first.target, '__pycache__')));
  writeFileSync(join(first.target, 'obsolete.py'), 'old');
  writeFileSync(join(source, '__init__.py'), 'updated checkout version');
  updateBlenderAddon({ engine, blender, run });
  assert(!existsSync(join(first.target, 'obsolete.py')));
  assert.equal(readFileSync(join(first.target, '__init__.py'), 'utf8'), 'updated checkout version');
  assert.equal(calls.length, 4);
  assert.deepEqual(readdirSync(addons), ['vecxy_usd']);
});

test('failed enable restores the previous addon without touching other addons', t => {
  const { engine, addons } = fixture(t);
  const target = join(addons, 'vecxy_usd');
  mkdirSync(target, { recursive: true });
  writeFileSync(join(target, '__init__.py'), 'previous install');
  mkdirSync(join(addons, 'unrelated'));
  const run = (_, args) => args.at(-1).includes('VECXY_BLENDER_INFO')
    ? { status: 0, stdout: 'VECXY_BLENDER_INFO=' + JSON.stringify({ version: [5, 2], addons }) }
    : { status: 1, stderr: 'enable failed' };
  assert.throws(() => updateBlenderAddon({ engine, blender: 'blender', run }), /enable failed/);
  assert.equal(readFileSync(join(target, '__init__.py'), 'utf8'), 'previous install');
  assert.deepEqual(readdirSync(addons).sort(), ['unrelated', 'vecxy_usd']);
});

test('explicit Blender path with spaces is validated without shell parsing', t => {
  const { root } = fixture(t);
  const binary = join(root, 'Blender 5.2', 'blender.exe');
  mkdirSync(join(root, 'Blender 5.2'));
  writeFileSync(binary, 'fixture');
  assert.equal(findBlender(binary), binary);
  assert.throws(() => findBlender(join(root, 'missing.exe')), /not found/);
});
