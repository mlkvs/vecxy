"""Bake supported shader UV graphs into ordinary, blendable glTF transform channels.

Temporary nodes/slots never become part of the author's rig. Blender evaluates the
drivers; this evaluator only resolves the scalar/vector graph feeding Mapping.
"""
from contextlib import contextmanager
import json
import math
import struct

import bpy

MARKER = 'vecxyMaterialAnimation'


def input_value(socket, visiting=None):
    visiting = set() if visiting is None else visiting
    if not socket.is_linked:
        value = socket.default_value
        return tuple(value) if socket.type == 'VECTOR' else value
    return output_value(socket.links[0].from_socket, visiting)


def output_value(socket, visiting):
    node = socket.node
    key = socket.as_pointer()
    if key in visiting:
        raise ValueError(f'{node.name}: cyclic material animation graph')
    visiting.add(key)
    try:
        if node.type == 'VALUE':
            return socket.default_value
        if node.type == 'COMBXYZ':
            return tuple(input_value(i, visiting) for i in node.inputs)
        if node.type == 'REROUTE':
            return input_value(node.inputs[0], visiting)
        if node.type == 'MATH':
            a, b = (input_value(i, visiting) for i in node.inputs[:2])
            operations = {
                'GREATER_THAN': lambda: float(a > b), 'LESS_THAN': lambda: float(a < b),
                'ADD': lambda: a + b, 'SUBTRACT': lambda: a - b,
                'MULTIPLY': lambda: a * b, 'DIVIDE': lambda: a / b if b else 0.,
                'MINIMUM': lambda: min(a, b), 'MAXIMUM': lambda: max(a, b),
                'FLOOR': lambda: math.floor(a), 'CEIL': lambda: math.ceil(a),
                'ROUND': lambda: math.floor(a + .5), 'FRACT': lambda: a - math.floor(a),
            }
            if node.operation not in operations:
                raise ValueError(f'{node.name}: unsupported animated Math {node.operation}')
            value = operations[node.operation]()
            return min(1., max(0., value)) if node.use_clamp else value
        if node.type == 'MIX' and node.data_type == 'VECTOR' and node.factor_mode == 'UNIFORM':
            factor = input_value(node.inputs[0], visiting)
            if node.clamp_factor:
                factor = min(1., max(0., factor))
            a, b = (input_value(node.inputs[i], visiting) for i in (4, 5))
            return tuple(x * (1 - factor) + y * factor for x, y in zip(a, b))
        raise ValueError(f'{node.name}: unsupported animated UV node {node.type}')
    finally:
        visiting.remove(key)


def mappings(meshes):
    result = []
    materials = {m for obj in meshes for m in obj.data.materials if m and m.node_tree}
    for material in sorted(materials, key=lambda m: m.name):
        tree = material.node_tree
        shader = next((n for n in tree.nodes if n.type == 'BSDF_PRINCIPLED'), None)
        if not shader or not shader.inputs['Base Color'].is_linked:
            continue
        texture = shader.inputs['Base Color'].links[0].from_node
        if texture.type != 'TEX_IMAGE' or not texture.inputs['Vector'].is_linked:
            continue
        mapping = texture.inputs['Vector'].links[0].from_node
        if mapping.type != 'MAPPING':
            raise ValueError(f'{material.name}: animated base texture requires a Mapping node')
        if mapping.vector_type != 'POINT':
            raise ValueError(f'{material.name}: animated Mapping must use Point coordinates')
        uv = mapping.inputs['Vector']
        if not uv.is_linked or uv.links[0].from_node.type not in {'TEX_COORD', 'UVMAP'}:
            raise ValueError(f'{material.name}: animated Mapping must start with UV coordinates')
        if uv.links[0].from_node.type == 'TEX_COORD' and uv.links[0].from_socket.name != 'UV':
            raise ValueError(f'{material.name}: use UV, not generated/object coordinates')
        result.append((material, mapping, texture))
    return result


def uv_transform(mapping):
    location = input_value(mapping.inputs['Location'])
    rotation = input_value(mapping.inputs['Rotation'])
    scale = input_value(mapping.inputs['Scale'])
    if any(abs(v) > 1e-6 for v in rotation):
        raise ValueError(f'{mapping.name}: rotating animated UVs is not supported')
    if not all(math.isfinite(v) for v in (*location, *scale)):
        raise ValueError(f'{mapping.name}: material animation contains a non-finite value')
    # glTF uses top-left texture coordinates: v' = sy*v + 1 - sy - ty.
    # Blender Y-up export converts (x, y, z) -> (x, z, -y).
    return (location[0], 0., 1 - scale[1] - location[1]), (scale[0], 1., scale[1])


@contextmanager
def bake_materials(context, collection, meshes, rigs, mapping):
    if not collection.vecxy_character.material_animation:
        yield []
        return
    from .characters import available_actions, curve_bone_on_rig
    from bpy_extras.anim_utils import action_get_channelbag_for_slot

    graphs = mappings(meshes)
    if not graphs:
        yield []
        return
    if len(rigs) != 1:
        raise ValueError('Material animation requires one character rig')
    rig = rigs[0]
    actions = ([] if collection.vecxy_character.clip_mode == 'NONE' else
               [a for a in available_actions(rigs, meshes) if mapping is None or a.name in mapping])
    animation = rig.animation_data_create()
    previous_action, previous_slot = animation.action, animation.action_slot
    previous_frame, previous_subframe = context.scene.frame_current, context.scene.frame_subframe
    pose = [(b, b.matrix_basis.copy(), {k: b[k] for k in b.keys()}) for b in rig.pose.bones]
    tracks = [(t, t.mute) for t in animation.nla_tracks]
    helpers, slots, links = [], [], []
    try:
        for material, graph, texture in graphs:
            helper = bpy.data.objects.new(f'__VecxyUV_{material.name}', None)
            collection.objects.link(helper)
            helper[MARKER] = material.name
            helper.select_set(True)
            helpers.append(helper)
        for track, _ in tracks:
            track.mute = True
        for action in actions:
            rig_slot = next((s for s in action.slots if (bag := action_get_channelbag_for_slot(action, s))
                             and any(curve_bone_on_rig(f.data_path, rig) for f in bag.fcurves)), None)
            if rig_slot is None:
                raise ValueError(f'{action.name}: material animation has no compatible rig slot')
            for bone, _, properties in pose:
                bone.matrix_basis.identity()
                for key, value in properties.items():
                    bone[key] = value
            animation.action = action
            animation.action_slot = rig_slot
            for helper in helpers:
                slot = action.slots.new(id_type='OBJECT', name=helper.name)
                slots.append((action, slot))
                helper.animation_data_create().action = action
                helper.animation_data.action_slot = slot
            first, last = (int(v) for v in action.frame_range)
            for frame in range(first, last + 1):
                context.scene.frame_set(frame)
                context.view_layer.update()
                for helper, (_, graph, _) in zip(helpers, graphs):
                    helper.location, helper.scale = uv_transform(graph)
                    helper.keyframe_insert('location', frame=frame, group='Material UV')
                    helper.keyframe_insert('scale', frame=frame, group='Material UV')
            for helper in helpers:
                track = helper.animation_data.nla_tracks.new()
                strip = track.strips.new(action.name, first, action)
                strip.action_slot = helper.animation_data.action_slot
                track.mute = True
                helper.animation_data.action = None
        animation.action = previous_action
        if previous_action:
            animation.action_slot = previous_slot
        context.scene.frame_set(previous_frame, subframe=previous_subframe)
        context.view_layer.update()
        for helper, (_, graph, _) in zip(helpers, graphs):
            helper.location, helper.scale = uv_transform(graph)
        # Export the untransformed texture. Runtime applies the baked transform.
        for material, graph, texture in graphs:
            socket = texture.inputs['Vector']
            original = socket.links[0].from_socket
            links.append((material.node_tree, original, socket))
            material.node_tree.links.new(graph.inputs['Vector'].links[0].from_socket, socket)
        yield helpers
    finally:
        for tree, source, destination in links:
            tree.links.new(source, destination)
        for helper in helpers:
            bpy.data.objects.remove(helper, do_unlink=True)
        for action, slot in slots:
            action.slots.remove(slot)
        animation.action = previous_action
        if previous_action:
            animation.action_slot = previous_slot
        for track, mute in tracks:
            track.mute = mute
        for bone, basis, properties in pose:
            bone.matrix_basis = basis
            for key, value in properties.items():
                bone[key] = value
        context.scene.frame_set(previous_frame, subframe=previous_subframe)


def finish_materials(path):
    contents = path.read_bytes()
    length = struct.unpack_from('<I', contents, 12)[0]
    document = json.loads(contents[20:20 + length])
    result = []
    helpers = set()
    for index, node in enumerate(document.get('nodes', [])):
        extras = node.get('extras', {})
        material = extras.pop(MARKER, None)
        if material is None:
            continue
        if not extras:
            node.pop('extras', None)
        indices = {i for i, m in enumerate(document.get('materials', [])) if m.get('name') == material}
        targets = [{'node': n, 'primitive': p} for n, owner in enumerate(document['nodes'])
                   if 'mesh' in owner
                   for p, primitive in enumerate(document['meshes'][owner['mesh']]['primitives'])
                   if primitive.get('material') in indices]
        if not targets:
            raise ValueError(f'{material}: no exported material animation targets')
        helpers.add(index)
        result.append({'node': index, 'targets': targets})
    if not result:
        return []
    for animation in document.get('animations', []):
        for channel in animation['channels']:
            if channel['target'].get('node') in helpers:
                animation['samplers'][channel['sampler']]['interpolation'] = 'STEP'
    payload = json.dumps(document, separators=(',', ':'), ensure_ascii=False).encode('utf-8')
    payload += b' ' * (-len(payload) % 4)
    tail = contents[20 + length:]
    path.write_bytes(struct.pack('<4sIII4s', b'glTF', 2, 20 + len(payload) + len(tail), len(payload), b'JSON')
                     + payload + tail)
    return result
