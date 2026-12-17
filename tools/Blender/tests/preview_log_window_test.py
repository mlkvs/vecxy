"""Requires a desktop and Tk: live window, stage transitions, errors and clipboard."""
import importlib.util
import json
from pathlib import Path
import sys
import tempfile
import time
import tkinter as tk
from tkinter import ttk
from tkinter.scrolledtext import ScrolledText
from unittest.mock import patch

module = Path(__file__).resolve().parents[1] / 'vecxy_usd/preview_log.py'
spec = importlib.util.spec_from_file_location('preview_log', module)
viewer = importlib.util.module_from_spec(spec)
spec.loader.exec_module(viewer)
original = tk.Tk
errors = []

with tempfile.TemporaryDirectory(prefix='Vecxy logs ') as directory:
    log = Path(directory) / 'launch.log'
    state = log.with_suffix('.json')
    log.write_text('Character: Леонид\n', encoding='utf-8')
    state.write_text(json.dumps({'stage': 'Preparing preview', 'revision': 1,
                                'started': time.time(), 'active': True}), encoding='utf-8')

    def create():
        root = original()

        def guarded(action):
            try:
                action()
            except BaseException as error:
                errors.append(error)
                root.destroy()

        def widgets():
            def children(owner):
                for child in owner.winfo_children():
                    yield child
                    yield from children(child)
            return list(children(root))

        def stage_text():
            return [root.getvar(w.cget('textvariable')) for w in widgets()
                    if isinstance(w, ttk.Label) and w.cget('textvariable')]

        def building():
            assert 'Preparing preview' in stage_text(), stage_text()
            with log.open('a', encoding='utf-8') as stream:
                stream.write('Packaging game assets...\n')

        def failed():
            assert 'Packaging assets' in stage_text(), stage_text()
            with log.open('a', encoding='utf-8') as stream:
                stream.write('Traceback: ошибка экспорта\n')
            state.write_text(json.dumps({'stage': 'Preview failed (exit 7)', 'revision': 2,
                                        'started': time.time() - 3, 'finished': time.time(), 'active': False}), encoding='utf-8')

        def verify():
            assert 'Preview failed (exit 7)' in stage_text(), stage_text()
            text = next(w for w in widgets() if isinstance(w, ScrolledText))
            assert text.tag_ranges('error')
            next(w for w in widgets() if isinstance(w, ttk.Button) and w.cget('text') == 'Copy log').invoke()
            copied = root.clipboard_get()
            assert 'Леонид' in copied and 'Packaging game assets' in copied and 'ошибка экспорта' in copied, copied
            root.destroy()

        root.after(400, lambda: guarded(building))
        root.after(850, lambda: guarded(failed))
        root.after(1300, lambda: guarded(verify))
        return root

    with patch.object(tk, 'Tk', side_effect=create), patch.object(sys, 'argv', [str(module), str(log), str(state)]):
        viewer.main()
    if errors:
        raise errors[0]
print('Preview log window tests PASSED: live updates, launch stages, persistent failure, highlighting, full clipboard.')
