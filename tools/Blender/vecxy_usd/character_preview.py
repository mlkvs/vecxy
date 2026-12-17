"""One-click export and non-blocking launch through the installed vecxy npm CLI."""
from pathlib import Path
import os
import subprocess

import bpy

from . import cli

_process = None
_error = ''
_log = None


def running():
    return _process is not None and _process.poll() is None


def poll():
    global _error, _process
    if running():
        return 1.
    if _process is not None:
        if _process.returncode:
            _error = 'Preview failed. See Vecxy Preview Log in the Text Editor.'
            report = bpy.data.texts.get('Vecxy Preview Log') or bpy.data.texts.new('Vecxy Preview Log')
            report.clear()
            report.write(_log.read_text(encoding='utf-8', errors='replace') if _log and _log.exists() else _error)
        _process = None
    for window in bpy.context.window_manager.windows:
        for area in window.screen.areas:
            if area.type == 'VIEW_3D':
                area.tag_redraw()
    return None


def launch(context):
    global _process, _error, _log
    from .characters import active_collection, is_character
    from .decals import asset_directory

    if running():
        raise ValueError('Preview is already running')
    command = cli.command()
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
    # Check the launch environment before touching any runtime assets.
    _error = ''
    if bpy.ops.vecxy.export_character(filepath=str(output)) != {'FINISHED'}:
        raise ValueError('Character export failed')
    prototype = output.with_suffix('.character.prototype').relative_to(root).as_posix()
    repository = next((p for p in (project, *project.parents) if (p / '.agents').is_dir()), None)
    logs = repository / '.agents/local/character-preview' if repository else project / '.vecxy/logs'
    logs.mkdir(parents=True, exist_ok=True)
    _log = logs / 'launch.log'
    environment = {**os.environ, 'PATH': str(Path(command[0]).parent) + os.pathsep + os.environ.get('PATH', '')}
    with _log.open('w', encoding='utf-8') as log:
        _process = subprocess.Popen([*command, 'run', '--', '--character-preview', prototype],
                                    cwd=project, stdin=subprocess.DEVNULL, stdout=log, stderr=subprocess.STDOUT,
                                    env=environment, shell=False,
                                    **({'creationflags': subprocess.CREATE_NEW_PROCESS_GROUP} if os.name == 'nt'
                                       else {'start_new_session': True}))
    if not bpy.app.timers.is_registered(poll):
        bpy.app.timers.register(poll, first_interval=1.)


class VECXY_OT_preview_character(bpy.types.Operator):
    bl_idname = 'vecxy.preview_character'
    bl_label = 'Preview in Engine'
    bl_description = 'Export this character and open a playable preview. Press ~ in the game for animations and scenes'

    @classmethod
    def poll(cls, context):
        from .characters import active_collection, is_character
        return context.mode == 'OBJECT' and is_character(active_collection(context)) and not running()

    def execute(self, context):
        try:
            launch(context)
        except (OSError, RuntimeError, ValueError) as error:
            self.report({'ERROR'}, str(error))
            return {'CANCELLED'}
        return {'FINISHED'}


def draw(layout):
    layout.operator(VECXY_OT_preview_character.bl_idname,
                    text='Preview Running' if running() else 'Preview in Engine', icon='PLAY')
    if _error:
        layout.label(text='Preview failed — see Text Editor log', icon='ERROR')


def register():
    bpy.utils.register_class(VECXY_OT_preview_character)


def unregister():
    if bpy.app.timers.is_registered(poll):
        bpy.app.timers.unregister(poll)
    bpy.utils.unregister_class(VECXY_OT_preview_character)
