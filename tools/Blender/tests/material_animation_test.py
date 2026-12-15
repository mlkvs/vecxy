"""Run: blender -b --factory-startup --python tools/Blender/tests/material_animation_test.py"""
import json
from pathlib import Path
import struct
import sys
import tempfile

import bpy

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import vecxy_usd
from vecxy_usd.material_animation import bake_materials

vecxy_usd.register()
bpy.ops.preferences.addon_enable(module='io_scene_gltf2')
bpy.ops.object.select_all(action='SELECT')
bpy.ops.object.delete(use_global=False)
collection = bpy.data.collections.new('Fixture')
bpy.context.scene.collection.children.link(collection)
rig = bpy.data.objects.new('Fixture.Rig', bpy.data.armatures.new('Fixture.Rig'))
collection.objects.link(rig)
bpy.context.view_layer.objects.active = rig
rig.select_set(True)
bpy.ops.object.mode_set(mode='EDIT')
bone = rig.data.edit_bones.new('Selector')
bone.head, bone.tail = (0, 0, 0), (0, 0, 1)
bpy.ops.object.mode_set(mode='OBJECT')
mesh = bpy.data.meshes.new('Fixture.Mesh')
mesh.from_pydata([(0, 0, 0), (1, 0, 0), (0, 0, 1)], [], [(0, 1, 2)])
obj = bpy.data.objects.new('Fixture.Face', mesh)
collection.objects.link(obj)
obj.parent = rig
modifier = obj.modifiers.new('Skin', 'ARMATURE')
modifier.object = rig
obj.vertex_groups.new(name='Selector').add([0, 1, 2], 1, 'REPLACE')
material = bpy.data.materials.new('Fixture.Face')
material.use_nodes = True
mesh.materials.append(material)
tree = material.node_tree
shader = next(n for n in tree.nodes if n.type == 'BSDF_PRINCIPLED')
texture = tree.nodes.new('ShaderNodeTexImage')
texture.image = bpy.data.images.new('Fixture.Atlas', 8, 8)
texture.image.generated_color = (1, 1, 1, 1)
texture.interpolation = 'Closest'
uv = tree.nodes.new('ShaderNodeTexCoord')
mapping = tree.nodes.new('ShaderNodeMapping')
combine = tree.nodes.new('ShaderNodeCombineXYZ')
compare = tree.nodes.new('ShaderNodeMath')
compare.operation = 'GREATER_THAN'
compare.inputs[1].default_value = .1
value = tree.nodes.new('ShaderNodeValue')
driver = value.outputs[0].driver_add('default_value').driver
variable = driver.variables.new()
variable.name, variable.type = 'selector', 'TRANSFORMS'
target = variable.targets[0]
target.id, target.bone_target = rig, 'Selector'
target.transform_type, target.transform_space = 'LOC_Z', 'LOCAL_SPACE'
driver.expression = 'selector'
for source, destination in [(uv.outputs['UV'], mapping.inputs['Vector']),
                             (mapping.outputs[0], texture.inputs['Vector']),
                             (texture.outputs['Color'], shader.inputs['Base Color']),
                             (value.outputs[0], compare.inputs[0]),
                             (compare.outputs[0], combine.inputs['X']),
                             (combine.outputs[0], mapping.inputs['Location'])]:
    tree.links.new(source, destination)
for name, positions in [('blink', [0, .2, 0]), ('idle', [0, 0, 0])]:
    action = bpy.data.actions.new(name)
    action.use_fake_user = True
    rig.animation_data_create().action = action
    for frame, z in zip([1, 3, 5], positions):
        rig.pose.bones['Selector'].location.z = z
        rig.pose.bones['Selector'].keyframe_insert('location', frame=frame)
settings = collection.vecxy_character
settings.enabled, settings.material_animation = True, True
settings.default_animation = 'idle'
bpy.context.scene.vecxy_character_collection = collection
rig.animation_data.action = bpy.data.actions['idle']
bpy.context.scene.frame_set(2)


def read_glb(path):
    data = path.read_bytes()
    length = struct.unpack_from('<I', data, 12)[0]
    document = json.loads(data[20:20 + length])
    return document, data[28 + length:]


def samples(document, binary, animation, node):
    channel = next(c for c in animation['channels']
                   if c['target']['node'] == node and c['target']['path'] == 'translation')
    sampler = animation['samplers'][channel['sampler']]
    assert sampler['interpolation'] == 'STEP'
    accessor = document['accessors'][sampler['output']]
    view = document['bufferViews'][accessor['bufferView']]
    offset = view.get('byteOffset', 0) + accessor.get('byteOffset', 0)
    return [struct.unpack_from('<3f', binary, offset + 12 * i) for i in range(accessor['count'])]


original_slots = {a.name: len(a.slots) for a in bpy.data.actions}
with tempfile.TemporaryDirectory() as temporary:
    root = Path(temporary)
    (root / 'Assets').mkdir()
    bpy.context.scene.vecxy_usd.export_path = str(root / 'Assets' / 'Fixture.usda')
    output = root / 'Assets' / 'Fixture.glb'
    for attempt in range(2):
        assert bpy.ops.vecxy.export_character(filepath=str(output)) == {'FINISHED'}
        descriptor = json.loads(output.with_suffix('.character.prototype').read_text())['data']
        assert len(descriptor['materialAnimations']) == 1
        binding = descriptor['materialAnimations'][0]
        document, binary = read_glb(output)
        clips = {a['name']: a for a in document['animations']}
        blink = samples(document, binary, clips['blink'], binding['node'])
        idle = samples(document, binary, clips['idle'], binding['node'])
        assert any(p[0] == 1 for p in blink), blink
        assert all(p[0] == 0 for p in idle), idle
        assert not any(o.name.startswith('__VecxyUV') for o in bpy.data.objects)
        assert original_slots == {a.name: len(a.slots) for a in bpy.data.actions}
        assert texture.inputs['Vector'].links[0].from_node == mapping
        assert rig.animation_data.action.name == 'idle'
        assert bpy.context.scene.frame_current == 2
    # Fail during baking: temporary nodes/slots and the author's state must still be restored.
    compare.operation = 'SINE'
    try:
        with bake_materials(bpy.context, collection, [obj], [rig], None):
            raise AssertionError('Unsupported graph was accepted')
    except ValueError as error:
        assert 'unsupported' in str(error)
    assert not any(o.name.startswith('__VecxyUV') for o in bpy.data.objects)
    assert original_slots == {a.name: len(a.slots) for a in bpy.data.actions}
    assert rig.animation_data.action.name == 'idle'
    assert bpy.context.scene.frame_current == 2
    compare.operation = 'GREATER_THAN'
    settings.clip_mode = 'NONE'
    assert bpy.ops.vecxy.export_character(filepath=str(output)) == {'FINISHED'}
    document, _ = read_glb(output)
    assert not document.get('animations')
    descriptor = json.loads(output.with_suffix('.character.prototype').read_text())['data']
    assert len(descriptor['materialAnimations']) == 1
    source = document['nodes'][descriptor['materialAnimations'][0]['node']]
    assert source.get('translation', [0, 0, 0]) == [0, 0, 0]
print('Material animation tests PASSED: driver bake, STEP channels, two exports, independent clips, failure cleanup.')
