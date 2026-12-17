"""One-click export and non-blocking launch through the installed vecxy npm CLI."""
from pathlib import Path
from contextlib import contextmanager, redirect_stdout, redirect_stderr
import json
import os
import shutil
import subprocess
import sys
import time
import traceback

import bpy

from . import cli

_process = None
_error = ''
_log = None
_state = {}
_viewer = None
_pending = None
_reader = None


def busy():
    return _pending is not None or _process is not None


def set_status(stage, active=True):
    _state.update(stage=stage, active=active, revision=_state.get('revision', 0) + 1)
    if not active:
        _state['finished'] = time.time()
    write_state()


def write_state():
    if _log:
        destination = _log.with_suffix('.json')
        temporary = destination.with_suffix('.tmp')
        temporary.write_text(json.dumps(_state), encoding='utf-8')
        # A Windows reader can briefly hold the destination without delete sharing.
        # Keep the new state and retry from poll rather than failing the launch.
        try:
            temporary.replace(destination)
        except PermissionError:
            if not bpy.app.timers.is_registered(flush_state):
                bpy.app.timers.register(flush_state, first_interval=.1)


def flush_state():
    write_state()
    return .1 if _log and _log.with_suffix('.tmp').exists() else None


def append(message):
    if _log:
        with _log.open('a', encoding='utf-8') as stream:
            stream.write(message + '\n')


@contextmanager
def export_output():
    # Capture Python output plus native Blender/exporter diagnostics. Restore both
    # descriptors even when an operator raises. The viewer lives in another process.
    sys.stdout.flush()
    sys.stderr.flush()
    with _log.open('a', encoding='utf-8', buffering=1) as stream:
        descriptors = []
        try:
            for number in (1, 2):
                try:
                    saved = os.dup(number)
                    descriptors.append((number, saved))
                    os.dup2(stream.fileno(), number)
                except OSError:
                    pass
            with redirect_stdout(stream), redirect_stderr(stream):
                yield
        finally:
            stream.flush()
            for number, saved in descriptors:
                os.dup2(saved, number)
                os.close(saved)


def viewer_command(project):
    candidates = []
    environment = project / '.vecxy/usd-env' / ('Scripts/python.exe' if os.name == 'nt' else 'bin/python')
    if environment.is_file():
        candidates.append([str(environment)])
    for executable, prefix in ([('py', ['-3']), ('python', []), ('python3', [])] if os.name == 'nt'
                               else [('python3', []), ('python', [])]):
        if path := shutil.which(executable):
            candidates.append([path, *prefix])
    for command in candidates:
        try:
            result = subprocess.run([*command, '-c', 'import tkinter'], stdin=subprocess.DEVNULL,
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=5,
                                    **({'creationflags': subprocess.CREATE_NO_WINDOW} if os.name == 'nt' else {}))
            if result.returncode == 0:
                return command
        except (OSError, subprocess.TimeoutExpired):
            continue
    return None


def open_log(context):
    global _viewer
    if _viewer is not None and _viewer.poll() is None:
        _state['focus'] = _state.get('focus', 0) + 1
        write_state()
        return
    if command := viewer_command(Path(_state['project'])):
        with _log.with_suffix('.viewer.log').open('a', encoding='utf-8') as diagnostic:
            _viewer = subprocess.Popen([*command, str(Path(__file__).with_name('preview_log.py')),
                                        str(_log), str(_log.with_suffix('.json'))], stdin=subprocess.DEVNULL,
                                       stdout=diagnostic, stderr=diagnostic, shell=False,
                                       **({'creationflags': subprocess.CREATE_NO_WINDOW} if os.name == 'nt'
                                          else {'start_new_session': True}))
        return
    # Minimal Python installations may omit Tk. Keep a live Blender log as fallback.
    append('[Vecxy] Python Tk is unavailable; showing the log in a Blender window.')
    show_text_window(context)


def show_text_window(context):
    report = bpy.data.texts.get('Vecxy Preview Log') or bpy.data.texts.new('Vecxy Preview Log')
    before = set(context.window_manager.windows)
    bpy.ops.screen.area_dupli('INVOKE_DEFAULT')
    created = next((window for window in context.window_manager.windows if window not in before), None)
    if created:
        area = created.screen.areas[0]
        area.type = 'TEXT_EDITOR'
        area.spaces.active.text = report


def sync_text():
    if _reader:
        try:
            text = _reader.read()
        except OSError:
            text = ''
        if text:
            report = bpy.data.texts.get('Vecxy Preview Log') or bpy.data.texts.new('Vecxy Preview Log')
            report.write(text)
    for window in bpy.context.window_manager.windows:
        for area in window.screen.areas:
            if area.type in {'VIEW_3D', 'TEXT_EDITOR'}:
                area.tag_redraw()


def running():
    return _process is not None and _process.poll() is None


def poll():
    global _error, _process
    write_state()
    sync_text()
    if running():
        return .25
    if _process is not None:
        if _process.returncode:
            _error = f'Preview failed (exit {_process.returncode})'
            append('[Vecxy] ' + _error)
            set_status(_error, active=False)
        else:
            append('[Vecxy] Preview closed.')
            set_status('Preview closed', active=False)
        _process = None
    sync_text()
    return None


def launch(context):
    global _error, _log, _pending, _reader, _state, _viewer
    from .characters import active_collection, is_character
    from .decals import asset_directory

    if busy():
        raise ValueError('Preview is already running')
    root = asset_directory(context)
    project = root.parent
    if not any(project.glob('*.csproj')):
        raise ValueError('Choose this project\'s Assets directory')
    collection = active_collection(context)
    if not is_character(collection):
        raise ValueError('Choose a Character collection')
    saved = collection.vecxy_character.export_path
    output = Path(bpy.path.abspath(saved)) if saved else root / 'Characters' / (bpy.path.clean_name(collection.name) + '.glb')
    output = output.with_suffix('.glb').resolve()
    if not output.is_relative_to(root):
        raise ValueError('Export the character inside Assets')
    prototype = output.with_suffix('.character.prototype').relative_to(root).as_posix()
    repository = next((p for p in (project, *project.parents) if (p / '.agents').is_dir()), None)
    logs = repository / '.agents/local/character-preview' if repository else project / '.vecxy/logs'
    logs.mkdir(parents=True, exist_ok=True)
    # Unique logs keep a previous window useful after starting the next preview.
    session = logs / (time.strftime('%Y%m%d-%H%M%S') + '-' + str(time.time_ns()))
    session.mkdir()
    _log = session / 'launch.log'
    _log.write_text('', encoding='utf-8')
    _state = {'started': time.time(), 'project': str(project)}
    _viewer = None
    _error = ''
    from .preview_log import LogReader
    _reader = LogReader(_log)
    report = bpy.data.texts.get('Vecxy Preview Log') or bpy.data.texts.new('Vecxy Preview Log')
    report.clear()
    append('[Vecxy] Character: ' + collection.name)
    append('[Vecxy] Blender: ' + bpy.data.filepath)
    append('[Vecxy] Project: ' + str(project))
    append('[Vecxy] Log: ' + str(_log))
    set_status('Preparing preview')
    try:
        open_log(context)
    except (OSError, RuntimeError) as error:
        append('[Vecxy] Log window: ' + str(error))
        show_text_window(context)
    _pending = (context.window, context.area, context.scene, collection, project, output, prototype)
    # Let the log window appear before Blender enters its synchronous exporter.
    bpy.app.timers.register(start_pending, first_interval=.5)


def start_pending():
    global _pending, _process, _error
    pending = _pending
    if pending is None:
        return None
    window, area, scene, collection, project, output, prototype = pending
    try:
        command = cli.command()
        set_status('Exporting character')
        append('[Vecxy] Exporting character...')
        with bpy.context.temp_override(window=window, area=area, scene=scene):
            # Use the collection captured at click time, even if selection changes.
            previous = scene.vecxy_character_collection
            scene.vecxy_character_collection = collection
            try:
                with export_output():
                    result = bpy.ops.vecxy.export_character(filepath=str(output))
                if result != {'FINISHED'}:
                    raise ValueError('Character export failed')
            finally:
                scene.vecxy_character_collection = previous
        append('[Vecxy] Export complete.')
        set_status('Preparing CLI')
        append('[Vecxy] Running: ' + subprocess.list2cmdline([*command, 'run', '--', '--character-preview', prototype]))
        environment = {**os.environ, 'PATH': str(Path(command[0]).parent) + os.pathsep + os.environ.get('PATH', ''),
                       'PYTHONUNBUFFERED': '1', 'NO_COLOR': '1'}
        with _log.open('a', encoding='utf-8') as log:
            _process = subprocess.Popen([*command, 'run', '--', '--character-preview', prototype],
                                    cwd=project, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                                    env=environment, shell=False,
                                    **({'creationflags': subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == 'nt'
                                       else {'start_new_session': True}))
        if not bpy.app.timers.is_registered(poll):
            bpy.app.timers.register(poll, first_interval=.25)
    except Exception as error:
        _error = str(error)
        append(traceback.format_exc())
        append('[Vecxy] Preview failed: ' + _error)
        set_status('Preview failed: ' + _error, active=False)
    finally:
        _pending = None
        sync_text()
    return None


class VECXY_OT_preview_character(bpy.types.Operator):
    bl_idname = 'vecxy.preview_character'
    bl_label = 'Preview in Engine'
    bl_description = 'Export this character and open a playable preview. Press ~ in the game for animations and scenes'

    @classmethod
    def poll(cls, context):
        from .characters import active_collection, is_character
        return context.mode == 'OBJECT' and is_character(active_collection(context)) and not busy()

    def execute(self, context):
        try:
            launch(context)
        except (OSError, RuntimeError, ValueError) as error:
            self.report({'ERROR'}, str(error))
            return {'CANCELLED'}
        return {'FINISHED'}


class VECXY_OT_preview_log(bpy.types.Operator):
    bl_idname = 'vecxy.preview_log'
    bl_label = 'Launch Log'
    bl_description = 'Open the full preview log and current launch stage'

    @classmethod
    def poll(cls, context):
        return _log is not None

    def execute(self, context):
        try:
            open_log(context)
        except (OSError, RuntimeError):
            show_text_window(context)
        return {'FINISHED'}


def draw(layout):
    row = layout.row(align=True)
    row.operator(VECXY_OT_preview_character.bl_idname,
                 text='Preview Running' if busy() else 'Preview in Engine', icon='PLAY')
    row.operator(VECXY_OT_preview_log.bl_idname, text='', icon='TEXT')
    if _error:
        layout.label(text='Preview failed — open Launch Log', icon='ERROR')


def register():
    bpy.utils.register_class(VECXY_OT_preview_character)
    bpy.utils.register_class(VECXY_OT_preview_log)


def unregister():
    global _pending
    if bpy.app.timers.is_registered(poll):
        bpy.app.timers.unregister(poll)
    if bpy.app.timers.is_registered(start_pending):
        bpy.app.timers.unregister(start_pending)
        set_status('Preview cancelled before export', active=False)
    _pending = None
    if bpy.app.timers.is_registered(flush_state):
        bpy.app.timers.unregister(flush_state)
    bpy.utils.unregister_class(VECXY_OT_preview_log)
    bpy.utils.unregister_class(VECXY_OT_preview_character)
