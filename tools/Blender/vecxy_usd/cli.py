"""Locate the installed npm CLI from Blender, including GUI-launched Windows sessions."""
import os
from pathlib import Path
import shutil


def command(configured=''):
    executable = configured or shutil.which('vecxy')
    if not executable:
        candidates = [Path.home() / '.local/bin/vecxy']
        if os.name == 'nt' and os.environ.get('APPDATA'):
            candidates.insert(0, Path(os.environ['APPDATA']) / 'npm/vecxy.cmd')
        executable = next((str(path) for path in candidates if path.is_file()), None)
    if not executable:
        raise ValueError('Install the vecxy npm CLI and reopen Blender')
    if os.name == 'nt' and Path(executable).suffix.lower() in {'.cmd', '.bat'}:
        # Launch Node directly instead of routing user-controlled paths through cmd.exe.
        script = Path(executable).parent / 'node_modules/vecxy/bin/vecxy.js'
        node = shutil.which('node')
        if not node:
            for root in [os.environ.get('ProgramFiles', ''), os.environ.get('LOCALAPPDATA', '')]:
                candidate = Path(root) / 'nodejs/node.exe'
                if candidate.is_file():
                    node = str(candidate)
                    break
        if not script.is_file() or not node:
            raise ValueError('Reinstall vecxy with npm and reopen Blender')
        return [node, str(script)]
    return [executable]
