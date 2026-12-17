"""Blender-side failure handling and export diagnostics without launching a game."""
from pathlib import Path
from types import SimpleNamespace
import json
import os
import sys
import tempfile
from unittest.mock import patch

import bpy

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import vecxy_usd
from vecxy_usd import character_preview as preview
from vecxy_usd.preview_log import LogReader

vecxy_usd.register()
with tempfile.TemporaryDirectory() as directory:
    root = Path(directory)
    preview._log = root / 'launch.log'
    preview._log.write_text('', encoding='utf-8')
    preview._reader = LogReader(preview._log)
    preview._state = {'started': 100, 'project': str(root)}
    # Even native output and an exception must be captured, with streams restored.
    original = sys.stdout
    try:
        with preview.export_output():
            print('Python exporter warning: проверка')
            os.write(2, b'Native exporter error\n')
            raise RuntimeError('export test')
    except RuntimeError:
        pass
    assert sys.stdout is original
    text = preview._log.read_text(encoding='utf-8')
    assert 'Python exporter warning: проверка' in text and 'Native exporter error' in text
    # A missing npm CLI must finish the visible session, preserve traceback, and unlock retry.
    preview._pending = (None, None, bpy.context.scene, None, root, root / 'fixture.glb', 'fixture.character.prototype')
    with patch.object(preview.cli, 'command', side_effect=ValueError('Install the vecxy npm CLI')):
        assert preview.start_pending() is None
    assert not preview.busy()
    state = json.loads(preview._log.with_suffix('.json').read_text())
    assert state['active'] is False and 'Install the vecxy npm CLI' in state['stage']
    assert 'Traceback' in preview._log.read_text()
    assert 'Install the vecxy npm CLI' in bpy.data.texts['Vecxy Preview Log'].as_string()
    # A Windows reader can briefly block atomic replacement. Retry terminal state too.
    with patch.object(Path, 'replace', side_effect=PermissionError('reader holds state')):
        preview.set_status('Retry terminal state', active=False)
    assert bpy.app.timers.is_registered(preview.flush_state)
    assert preview.flush_state() is None
    bpy.app.timers.unregister(preview.flush_state)
    assert json.loads(preview._log.with_suffix('.json').read_text())['stage'] == 'Retry terminal state'
    # Failed and successful child exits remain visible after the process is gone.
    for code, expected in [(7, 'Preview failed (exit 7)'), (0, 'Preview closed')]:
        preview._process = SimpleNamespace(poll=lambda: code, returncode=code)
        assert preview.poll() is None
        assert preview._process is None
        state = json.loads(preview._log.with_suffix('.json').read_text())
        assert state['active'] is False and state['stage'] == expected
        assert expected in preview._log.read_text()
vecxy_usd.unregister()
print('Preview launch log tests PASSED: Python/native capture, stream restoration, launch failure, child exits, retry.')
