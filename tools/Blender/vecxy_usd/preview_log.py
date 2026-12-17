"""Standalone launch log. Uses the project's Python, independently of Blender's UI thread."""
import codecs
import json
from pathlib import Path
import re
import time

ANSI = re.compile(r'\x1b\[[0-?]*[ -/]*[@-~]')


class LogReader:
    def __init__(self, path):
        self.path = Path(path)
        self.offset = 0
        self.decoder = codecs.getincrementaldecoder('utf-8')(errors='replace')

    def read(self):
        if not self.path.exists():
            return ''
        with self.path.open('rb') as stream:
            if self.path.stat().st_size < self.offset:
                self.offset = 0
                self.decoder.reset()
            stream.seek(self.offset)
            data = stream.read()
            self.offset = stream.tell()
        return ANSI.sub('', self.decoder.decode(data)).replace('\r\n', '\n').replace('\r', '\n')


def stage_from_output(text, previous):
    stage = previous
    for line in text.splitlines():
        if 'Preparing Vecxy CLI' in line:
            stage = 'Preparing CLI'
        elif 'Preparing game assets' in line or 'refreshing packages' in line:
            stage = 'Preparing assets'
        elif 'Packaging game assets' in line:
            stage = 'Packaging assets'
        elif 'Restoring and building game' in line or 'Determining projects to restore' in line:
            stage = 'Building game'
        elif 'Game process:' in line:
            stage = 'Starting game'
        elif '[OnInitialize]' in line:
            stage = 'Game running'
    return stage


def main():
    import os
    import subprocess
    import sys
    import tkinter as tk
    from tkinter import ttk
    from tkinter.scrolledtext import ScrolledText

    log, state_path = (Path(arg) for arg in sys.argv[1:3])
    reader = LogReader(log)
    root = tk.Tk()
    root.title('Vecxy — Character Preview')
    root.geometry('1000x640')
    root.minsize(650, 350)
    root.columnconfigure(0, weight=1)
    root.rowconfigure(2, weight=1)
    status = tk.StringVar(value='Preparing preview')
    elapsed = tk.StringVar(value='0:00')
    header = ttk.Frame(root, padding=(12, 10))
    header.grid(row=0, column=0, sticky='ew')
    header.columnconfigure(0, weight=1)
    ttk.Label(header, textvariable=status, font=('Segoe UI', 11, 'bold')).grid(row=0, column=0, sticky='w')
    ttk.Label(header, textvariable=elapsed).grid(row=0, column=1, sticky='e')
    progress = ttk.Progressbar(root, mode='indeterminate')
    progress.grid(row=1, column=0, sticky='ew', padx=12)
    progress.start(15)
    output = ScrolledText(root, wrap='none', font=('Consolas', 10), background='#17191d',
                          foreground='#e2e4e9', insertbackground='white', padx=10, pady=8)
    output.grid(row=2, column=0, sticky='nsew', padx=12, pady=10)
    output.configure(state='disabled')
    output.tag_configure('error', foreground='#ff8b8b')
    output.tag_configure('warning', foreground='#ebcf88')
    output.tag_configure('stage', foreground='#8ebdff')
    controls = ttk.Frame(root, padding=(12, 0, 12, 10))
    controls.grid(row=3, column=0, sticky='ew')
    follow = tk.BooleanVar(value=True)
    ttk.Checkbutton(controls, text='Follow log', variable=follow).pack(side='left')

    def copy():
        root.clipboard_clear()
        root.clipboard_append(output.get('1.0', 'end-1c'))
        root.update()

    def open_log():
        if os.name == 'nt':
            os.startfile(str(log))
        else:
            subprocess.Popen(['open' if sys.platform == 'darwin' else 'xdg-open', str(log)])

    ttk.Button(controls, text='Copy log', command=copy).pack(side='left', padx=10)
    ttk.Button(controls, text='Open file', command=open_log).pack(side='left')
    ttk.Button(controls, text='Close', command=root.destroy).pack(side='right')
    state = {}
    output_stage = 'Preparing preview'
    seen_state = None
    active = True
    stage_tail = ''
    progress_running = True
    focused = None

    def update():
        nonlocal state, seen_state, output_stage, active, stage_tail, progress_running, focused
        try:
            state = json.loads(state_path.read_text(encoding='utf-8'))
        except (OSError, ValueError):
            pass
        revision = state.get('revision')
        if revision != seen_state:
            seen_state = revision
            output_stage = state.get('stage', output_stage)
        if state.get('focus') != focused:
            focused = state.get('focus')
            root.deiconify()
            root.lift()
        try:
            text = reader.read()
        except OSError:
            text = ''
        if text:
            combined = stage_tail + text
            lines = combined.splitlines(keepends=True)
            stage_tail = lines.pop() if lines and not lines[-1].endswith(('\n', '\r')) else ''
            output_stage = stage_from_output(''.join(lines), output_stage)
            output.configure(state='normal')
            for line in text.splitlines(keepends=True):
                lower = line.lower()
                tag = ('error' if any(word in lower for word in ('error', 'exception', 'failed', 'traceback'))
                       else 'warning' if 'warning' in lower else 'stage' if line.startswith('[Vecxy]') else '')
                output.insert('end', line, tag)
            output.configure(state='disabled')
            if follow.get():
                output.see('end')
        active = state.get('active', True)
        if not active:
            output_stage = state.get('stage', output_stage)
        status.set(output_stage)
        seconds = max(0, int((time.time() if active else state.get('finished', time.time())) - state.get('started', time.time())))
        elapsed.set(f'{seconds // 60}:{seconds % 60:02}')
        should_run = active and output_stage != 'Game running'
        if not should_run and progress_running:
            progress.stop()
        elif should_run and not progress_running:
            progress.start(15)
        progress_running = should_run
        root.after(150, update)

    update()
    root.mainloop()


if __name__ == '__main__':
    main()
