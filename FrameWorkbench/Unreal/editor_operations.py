"""Structured operations in the already bound Unreal Editor."""
import hashlib
import json
import math
import os
import re
from pathlib import Path

import unreal as ue


def require(condition, message):
    if not condition:
        raise ValueError(message)


def name(value):
    require(isinstance(value, str) and re.fullmatch(r'[^\W\d]\w{0,79}', value), f'无效的 UE 名称：{value}')
    return value


def package(value):
    require(isinstance(value, str) and re.fullmatch(r'/Game/(?:\w+/)*\w+', value) and len(value) <= 220,
            f'请输入 /Game 包路径：{value}')
    return value


def object_path(path):
    return f'{path}.{path.rsplit("/", 1)[1]}'


def path_of(obj):
    return obj.get_path_name() if obj is not None else None


def disk(path, extension='.uasset'):
    root = Path(ue.Paths.convert_relative_path_to_full(ue.Paths.project_content_dir())).resolve()
    target = root / (package(path)[6:] + extension)
    require(target.resolve().is_relative_to(root), '目标文件超出本工程 Content。')
    return target


def number(value):
    require(type(value) in (int, float) and math.isfinite(value) and abs(value) <= 1e12, '数值无效或超出范围。')
    return value


def integer(value, low=0, high=1000000):
    require(type(value) is int and low <= value <= high, f'请输入 {low} 到 {high} 之间的整数。')
    return value


def boolean(value):
    require(type(value) is bool, '请输入布尔值。')
    return value


def numbers(value, length):
    require(isinstance(value, list) and len(value) == length, f'请输入 {length} 个数值。')
    return [number(item) for item in value]


def options(value, supported):
    require(isinstance(value, str) and value in supported, f'可用选项：{", ".join(supported)}')
    return value


def asset(path, kind=None):
    obj = ue.load_object(None, object_path(package(path)))
    require(obj is not None and obj.get_outermost().get_path_name().casefold() == path.casefold()
            and (kind is None or isinstance(obj, kind)), f'找不到该类型的资产：{path}')
    return obj


def empty(path):
    path = package(path)
    registry = ue.AssetRegistryHelpers.get_asset_registry()
    require(not registry.get_assets_by_package_name(path) and ue.find_object(None, object_path(path)) is None
            and not any(os.path.lexists(disk(path, ext)) for ext in ('.uasset', '.umap')), f'目标已存在：{path}')
    return path


def api(obj, method):
    require(obj is not None and hasattr(obj, method), f'当前 UE 缺少 API {method}。请查看 capabilities。')
    return getattr(obj, method)


def asset_tools():
    return ue.AssetToolsHelpers.get_asset_tools()


def actor_tools():
    return ue.get_editor_subsystem(ue.EditorActorSubsystem)


def levels():
    return ue.get_editor_subsystem(ue.LevelEditorSubsystem)


def map_path():
    world = ue.get_editor_subsystem(ue.UnrealEditorSubsystem).get_editor_world()
    return world.get_outermost().get_path_name() if world else None


def named_actor(path, kind=ue.Actor):
    matches = [actor for actor in actor_tools().get_all_level_actors()
               if isinstance(actor, kind) and actor.get_path_name() == path]
    require(len(matches) == 1, '该 Actor 路径在当前关卡中不可用。请重新查询 actors。')
    return matches[0]


def plain(value):
    if value is None or type(value) in (bool, int, float, str):
        return value
    if isinstance(value, ue.Object):
        return path_of(value)
    if isinstance(value, (ue.Color, ue.LinearColor)):
        return [value.r, value.g, value.b, value.a]
    if isinstance(value, ue.Vector):
        return [value.x, value.y, value.z]
    if isinstance(value, ue.Vector4):
        return [value.x, value.y, value.z, value.w]
    if isinstance(value, ue.Rotator):
        return [value.pitch, value.yaw, value.roll]
    return str(value)


def dirty_maps():
    return sorted(path_of(item) for item in api(ue.EditorLoadingAndSavingUtils, 'get_dirty_map_packages')())


def state(path):
    result = {}
    for ext in ('.uasset', '.umap'):
        file = disk(path, ext)
        if file.is_file():
            info = file.stat()
            result[ext] = [info.st_size, info.st_mtime_ns]
    return result


def describe(target, before, after, edit):
    return {'target': target, 'before': before, 'requested': after}, edit


def moved(actor):
    return {'location': plain(actor.get_actor_location()), 'rotation': plain(actor.get_actor_rotation()),
            'scale': plain(actor.get_actor_scale3d())}


def level_change(p, _, create):
    target = empty(p['path']) if create else package(p['path'])
    pending = dirty_maps()
    require(not pending, '请先保存或处理未保存的关卡：' + ', '.join(pending))
    before = map_path()
    if not create:
        require(disk(target, '.umap').is_file(), f'找不到已保存的关卡：{target}')

    def edit():
        if before != target or create:
            require((levels().new_level if create else levels().load_level)(target), f'UE 无法打开 {target}')
        require(map_path() == target, '打开后的关卡与目标不一致。')
        return {'readback': {'level': map_path()}, 'writtenPackages': [target] if create and disk(target, '.umap').is_file() else []}
    return describe(target, {'level': before, 'disk': state(target)}, {'create': create}, edit)


ACTORS = {'actor': 'Actor', 'static_mesh': 'StaticMeshActor', 'skeletal_mesh': 'SkeletalMeshActor',
          'camera': 'CameraActor', 'cine_camera': 'CineCameraActor', 'point_light': 'PointLight',
          'directional_light': 'DirectionalLight', 'spot_light': 'SpotLight', 'rect_light': 'RectLight',
          'post_process': 'PostProcessVolume'}


def spawn_actor(p, _):
    level = map_path()
    require(isinstance(level, str) and level.startswith('/Game/'), '先打开一个 /Game 关卡。')
    label = name(p['label'])
    kind = options(p['class'], ACTORS)
    actor_class = getattr(ue, ACTORS[kind], None)
    require(actor_class, f'此编辑器没有 {kind} 类。')
    require(all(actor.get_actor_label() != label for actor in actor_tools().get_all_level_actors()), 'Actor 标签已存在。')
    location = numbers(p['location'], 3)
    rotation = numbers(p.get('rotation', [0, 0, 0]), 3)
    mesh = None
    if 'mesh' in p:
        require(kind in ('static_mesh', 'skeletal_mesh'), 'mesh 适用于静态或骨骼网格 Actor。')
        mesh = asset(p['mesh'], ue.StaticMesh if kind == 'static_mesh' else ue.SkeletalMesh)

    def edit():
        actor = actor_tools().spawn_actor_from_class(actor_class, ue.Vector(*location), ue.Rotator(*rotation))
        require(actor, 'UE 无法放置 Actor。')
        actor.set_actor_label(label)
        if mesh is not None and kind == 'static_mesh':
            require(actor.get_component_by_class(ue.StaticMeshComponent).set_static_mesh(mesh), '无法设置静态网格。')
        if mesh is not None and kind == 'skeletal_mesh':
            component = actor.get_component_by_class(ue.SkeletalMeshComponent)
            component.set_skeletal_mesh_asset(mesh)
            require(component.get_skeletal_mesh_asset() == mesh, '无法设置骨骼网格。')
        return {'readback': {'actor': path_of(actor), 'label': actor.get_actor_label(), **moved(actor)}, 'dirtyPackages': [level]}
    return describe(level, {'level': level, 'labelExists': False}, p, edit)


def transform_actor(p, _):
    actor = named_actor(p['actor'])
    before = moved(actor)
    change = {prop: numbers(p[prop], 3) for prop in ('location', 'rotation', 'scale') if prop in p}
    require(change, '指定要修改的变换。')

    def edit():
        actor.modify()
        if 'location' in change:
            actor.set_actor_location(ue.Vector(*change['location']), False, False)
        if 'rotation' in change:
            actor.set_actor_rotation(ue.Rotator(*change['rotation']), False)
        if 'scale' in change:
            actor.set_actor_scale3d(ue.Vector(*change['scale']))
        return {'readback': moved(actor), 'dirtyPackages': [map_path()]}
    return describe(p['actor'], before, change, edit)


def assign_material(p, _):
    actor = named_actor(p['actor'])
    components = [component for component in actor.get_components_by_class(ue.MeshComponent)
                  if path_of(component) == p['component']]
    require(len(components) == 1, '该网格组件不属于当前 Actor。')
    component = components[0]
    slot = integer(p['slot'], 0, component.get_num_materials() - 1)
    material = asset(p['material'], ue.MaterialInterface)

    def edit():
        component.modify()
        validate_material(material)
        component.set_material(slot, material)
        require(component.get_material(slot) == material, '材质槽回读与目标不同。')
        return {'readback': {'slot': slot, 'material': path_of(material)}, 'dirtyPackages': [map_path()]}
    return describe(p['component'], path_of(component.get_material(slot)), p, edit)


CAMERA = {'field_of_view': number, 'aspect_ratio': number, 'constrain_aspect_ratio': boolean,
          'current_focal_length': number, 'current_aperture': number, 'post_process_blend_weight': number}
LIGHT = {'intensity': number, 'attenuation_radius': number, 'temperature': number,
         'use_temperature': boolean, 'cast_shadows': boolean, 'outer_cone_angle': number,
         'inner_cone_angle': number, 'light_color': lambda x: numbers(x, 4)}
POST = {'auto_exposure_bias': number, 'auto_exposure_min_brightness': number, 'auto_exposure_max_brightness': number,
        'bloom_intensity': number, 'vignette_intensity': number, 'ambient_occlusion_intensity': number,
        'color_saturation': lambda x: numbers(x, 4), 'color_contrast': lambda x: numbers(x, 4),
        'color_gamma': lambda x: numbers(x, 4), 'color_gain': lambda x: numbers(x, 4)}


def actor_settings(p, _, kind):
    actor = named_actor(p['actor'])
    if kind == 'post_process':
        require(isinstance(actor, ue.PostProcessVolume), '请选择 PostProcessVolume。')
        component, allowed = actor, POST
    elif kind == 'camera':
        component, allowed = actor.get_component_by_class(ue.CameraComponent), CAMERA
    else:
        component, allowed = actor.get_component_by_class(ue.LightComponent), LIGHT
    require(component, f'找不到 {kind} 组件。')
    values = p['values']
    require(isinstance(values, dict) and values and values.keys() <= allowed.keys(), f'可编辑属性：{", ".join(allowed)}')
    change = {key: allowed[key](value) for key, value in values.items()}
    subject = actor.get_editor_property('settings') if kind == 'post_process' else component
    before = {key: plain(subject.get_editor_property(key)) for key in change}

    def edit():
        actor.modify()
        component.modify()
        for key, value in change.items():
            if kind == 'post_process':
                subject.set_editor_property('override_' + key, True)
                subject.set_editor_property(key, ue.Vector4(*value) if isinstance(value, list) else value)
            elif key == 'light_color':
                component.set_light_color(ue.LinearColor(*value), False)
            elif key == 'intensity':
                component.set_intensity(value)
            else:
                subject.set_editor_property(key, value)
        if kind == 'post_process':
            actor.set_editor_property('settings', subject)
        return {'readback': {key: plain(subject.get_editor_property(key)) for key in change}, 'dirtyPackages': [map_path()]}
    return describe(p['actor'], before, change, edit)


PARAMETERS = {'scalar': 'scalar', 'color': 'vector', 'texture': 'texture', 'profile': 'profile'}


def validate_material(material):
    lib = ue.MaterialEditingLibrary
    root = material
    while isinstance(root, ue.MaterialInstance):
        root = root.get_editor_property('parent')
    require(isinstance(root, ue.Material), f'找不到有效的父材质：{path_of(material)}')
    errors = lib.recompile_material(root)
    require(not errors, '材质编译失败：' + ', '.join(str(item) for item in list(errors or [])[:6]))
    stats = lib.get_statistics(material)
    require(stats.num_pixel_shader_instructions > 0, f'缺少已编译的像素着色器：{path_of(material)}')
    return {'asset': path_of(material), 'pixelInstructions': stats.num_pixel_shader_instructions}


def material_parameter(p, _):
    material = asset(p['path'], ue.MaterialInstanceConstant)
    kind = options(p['kind'], PARAMETERS)
    lib = ue.MaterialEditingLibrary
    if kind == 'profile':
        profile = None if p['value'] is None else asset(p['value'], ue.SubsurfaceProfile)
        read = lambda: {'profile': path_of(material.get_editor_property('subsurface_profile')),
                        'override': material.get_editor_property('override_subsurface_profile')}

        def set_value():
            material.set_editor_property('subsurface_profile', profile)
            material.set_editor_property('override_subsurface_profile', profile is not None)
        expected = {'profile': path_of(profile), 'override': profile is not None}
    else:
        stem = PARAMETERS[kind]
        param = name(p.get('name'))
        names = api(lib, f'get_{stem}_parameter_names')(material)
        require(param in {str(item) for item in names}, f'找不到材质参数：{param}')
        value = p['value']
        value = (asset(value, ue.Texture) if kind == 'texture' else
                 ue.LinearColor(*numbers(value, 4)) if kind == 'color' else number(value))
        read = lambda: plain(api(lib, f'get_material_instance_{stem}_parameter_value')(material, param))
        expected = plain(value)

        def set_value():
            api(lib, f'set_material_instance_{stem}_parameter_value')(material, param, value)

    def edit():
        material.modify()
        set_value()
        lib.update_material_instance(material)
        actual = read()
        require(same_value(actual, expected), '材质参数回读与目标不同。')
        return {'readback': actual, 'dirtyPackages': [p['path']]}
    return describe(p['path'], read(), p, edit)


NODES = {'scalar': 'MaterialExpressionConstant', 'color': 'MaterialExpressionConstant3Vector',
         'scalar_parameter': 'MaterialExpressionScalarParameter', 'color_parameter': 'MaterialExpressionVectorParameter',
         'texture': 'MaterialExpressionTextureSample', 'multiply': 'MaterialExpressionMultiply', 'add': 'MaterialExpressionAdd'}


def material_nodes(material):
    return list(api(ue.MaterialEditingLibrary, 'get_material_expressions')(material))


def create_material_node(p, _):
    material = asset(p['path'], ue.Material)
    kind = options(p['type'], NODES)
    cls = getattr(ue, NODES[kind], None)
    require(cls, f'编辑器没有该节点类型：{kind}')
    x, y = [integer(item, -32768, 32768) for item in numbers(p.get('position', [0, 0]), 2)]
    fields = {}
    if kind in ('scalar', 'scalar_parameter'):
        fields['r' if kind == 'scalar' else 'default_value'] = number(p.get('value', 0))
    if kind in ('color', 'color_parameter'):
        fields['constant' if kind == 'color' else 'default_value'] = ue.LinearColor(*numbers(p.get('value', [0, 0, 0, 1]), 4))
    if kind.endswith('_parameter'):
        fields['parameter_name'] = name(p.get('name'))
    if kind == 'texture':
        fields['texture'] = asset(p.get('value'), ue.Texture)

    def edit():
        material.modify()
        node = ue.MaterialEditingLibrary.create_material_expression(material, cls, x, y)
        require(node, 'UE 创建材质节点失败。')
        for key, value in fields.items(): node.set_editor_property(key, value)
        require(node in material_nodes(material), '新节点未出现在材质中。')
        return {'readback': {'node': path_of(node), 'fields': {key: plain(node.get_editor_property(key)) for key in fields}},
                'dirtyPackages': [p['path']]}
    return describe(p['path'], [path_of(node) for node in material_nodes(material)], p, edit)


PINS = {'base_color': 'MP_BASE_COLOR', 'roughness': 'MP_ROUGHNESS', 'metallic': 'MP_METALLIC',
        'normal': 'MP_NORMAL', 'emissive': 'MP_EMISSIVE_COLOR', 'opacity': 'MP_OPACITY',
        'subsurface_color': 'MP_SUBSURFACE_COLOR', 'ambient_occlusion': 'MP_AMBIENT_OCCLUSION'}


def connect_material(p, _):
    material = asset(p['path'], ue.Material)
    nodes = {path_of(node): node for node in material_nodes(material)}
    source = nodes.get(p['from'])
    require(source, '源节点不属于该材质。')
    output = p.get('output', '')
    require(isinstance(output, str) and len(output) <= 80, '输出名称无效。')
    lib = ue.MaterialEditingLibrary
    if 'to' in p:
        target = nodes.get(p['to'])
        require(target and target != source, '目标节点不属于该材质或与源相同。')
        pin = name(p.get('input'))
        read = lambda: [path_of(node) for node in lib.get_inputs_for_material_expression(material, target)]
        apply = lambda: lib.connect_material_expressions(source, output, target, pin)
    else:
        pin = getattr(ue.MaterialProperty, PINS[options(p.get('property'), PINS)])
        read = lambda: path_of(lib.get_material_property_input_node(material, pin))
        apply = lambda: lib.connect_material_property(source, output, pin)

    def edit():
        material.modify()
        require(apply(), '连线失败，请检查 UE 节点及引脚。')
        return {'readback': {'connectionAccepted': True, 'input': read()}, 'dirtyPackages': [p['path']]}
    return describe(p['path'], read(), p, edit)


def create_asset(p, _, kind):
    path = empty(p['path'])
    folder, short = path.rsplit('/', 1)
    factories = {'material': ('Material', 'MaterialFactoryNew'),
                 'instance': ('MaterialInstanceConstant', 'MaterialInstanceConstantFactoryNew'),
                 'profile': ('SubsurfaceProfile', 'SubsurfaceProfileFactory'),
                 'sequence': ('LevelSequence', 'LevelSequenceFactoryNew')}
    cls_name, factory_name = factories[kind]
    cls, factory = getattr(ue, cls_name, None), getattr(ue, factory_name, None)
    require(cls and factory, f'编辑器没有该资产工厂：{kind}')
    parent = asset(p.get('parent'), ue.MaterialInterface) if kind == 'instance' else None

    def edit():
        obj = asset_tools().create_asset(short, folder, cls, factory())
        require(obj and path_of(obj) == object_path(path), '创建的资产与目标路径不同。')
        if parent is not None:
            ue.MaterialEditingLibrary.set_material_instance_parent(obj, parent)
            require(obj.get_editor_property('parent') == parent, '材质实例父级回读失败。')
        return {'readback': {'asset': path_of(obj), 'parent': path_of(parent)}, 'dirtyPackages': [path]}
    return describe(path, None, p, edit)


def import_asset(p, request):
    path = empty(p['path'])
    folder, short = path.rsplit('/', 1)
    source = request.get('importName')
    require(source and request.get('importHash'), '找不到经 PIX 验证的导入来源。')
    existing = {str(item.package_name) for item in ue.AssetRegistryHelpers.get_asset_registry().get_assets_by_path(folder, True)}

    def edit():
        source_file = request.get('importFile')
        require(source_file and Path(source_file).is_file(), '没有已校验的导入文件。')
        task = ue.AssetImportTask()
        for field, value in {'filename': source_file, 'destination_path': folder, 'destination_name': short,
                             'automated': True, 'replace_existing': False, 'save': False}.items():
            task.set_editor_property(field, value)
        if Path(source).suffix.lower() == '.fbx':
            opts = ue.FbxImportUI()
            opts.set_editor_property('automated_import_should_detect_type', False)
            opts.set_editor_property('mesh_type_to_import', ue.FBXImportType.FBXIT_STATIC_MESH)
            opts.set_editor_property('import_materials', False)
            opts.set_editor_property('import_textures', False)
            task.set_editor_property('options', opts)
        asset_tools().import_asset_tasks([task])
        imported = [obj for obj in task.get_objects() if obj is not None]
        paths = [obj.get_outermost().get_path_name() for obj in imported]
        require(paths and not (set(paths) & existing), f'导入未返回新资源：{paths}')
        if path not in paths:
            require(len(imported) == 1, f'导入生成多个意外包，请检查未保存的结果：{paths}')
            subsystem = ue.get_editor_subsystem(ue.EditorAssetSubsystem)
            require(subsystem.rename_loaded_asset(imported[0], path), f'无法将导入资产命名为 {path}，请检查 {paths}。')
            paths = [path]
        return {'readback': {'assets': [path_of(asset(item)) for item in paths]}, 'dirtyPackages': paths}
    return describe(path, {'existingPackages': sorted(existing)}, {'file': source, 'sha256': request['importHash']}, edit)


def blueprint_api():
    return getattr(ue, 'BlueprintEditorLibrary', None)


def compile_blueprint(obj):
    passed = api(blueprint_api(), 'compile_blueprint')(obj)
    if passed is None:
        status = plain(obj.get_editor_property('status')).upper()
        passed = 'UP_TO_DATE' in status or 'UPTODATE' in status
    require(passed, f'蓝图编译失败：{path_of(obj)}')


def blueprint_names(obj, method, *args):
    return sorted(str(value) for value in api(blueprint_api(), method)(obj, *args))


def create_blueprint(p, _):
    path = empty(p['path'])
    parents = {'actor': ue.Actor, 'pawn': ue.Pawn, 'actor_component': ue.ActorComponent}
    kind = options(p.get('parent', 'actor'), parents)
    create = api(blueprint_api(), 'create_blueprint_asset_with_parent')

    def edit():
        obj = create(path, parents[kind])
        require(obj is not None and path_of(obj) == object_path(path), '创建蓝图失败。')
        compile_blueprint(obj)
        return {'readback': {'asset': path_of(obj), 'compiled': True}, 'dirtyPackages': [path]}
    return describe(path, None, {'parent': kind}, edit)


def blueprint_variable(p, _):
    obj = asset(p['path'], ue.Blueprint)
    var = name(p['name'])
    lib = blueprint_api()
    existing = blueprint_names(obj, 'list_member_variable_names', False)
    defaults = lambda: ue.get_default_object(api(lib, 'generated_class')(obj))
    if var in existing:
        require('type' not in p, '编辑已有变量时只指定默认值。')
        before = plain(defaults().get_editor_property(var))
        require(type(before) in (bool, int, float, str), '该变量类型请使用 UE Python。')
        converter = {bool: boolean, int: lambda value: integer(value, -2147483648, 2147483647),
                     float: number, str: lambda value: checked_string(value, 2048)}[type(before)]
    else:
        kind = options(p.get('type'), ('bool', 'int', 'real', 'string'))
        add = api(lib, 'add_member_variable')
        pin_type = api(lib, 'get_basic_type_by_name')(kind)
        converter = {'bool': boolean, 'int': lambda value: integer(value, -2147483648, 2147483647),
                     'real': number, 'string': lambda value: checked_string(value, 2048)}[kind]
        before = None
    value = converter(p['value'])

    def edit():
        obj.modify()
        if var not in existing:
            require(add(obj, var, pin_type), 'UE 拒绝添加蓝图变量。')
            compile_blueprint(obj)
        cdo = defaults()
        cdo.modify()
        cdo.set_editor_property(var, value)
        compile_blueprint(obj)
        actual = plain(defaults().get_editor_property(var))
        require(actual == value or isinstance(actual, float) and math.isclose(actual, value, rel_tol=1e-6, abs_tol=1e-8),
                '蓝图变量默认值编译后回读失败。')
        return {'readback': {'variable': var, 'default': actual, 'compiled': True}, 'dirtyPackages': [p['path']]}
    return describe(p['path'], {'variables': existing, 'default': before}, p, edit)


def blueprint_function(p, _):
    obj = asset(p['path'], ue.Blueprint)
    function = name(p['name'])
    lib = blueprint_api()
    names = blueprint_names(obj, 'list_graph_names')
    require(function.casefold() not in {item.casefold() for item in names}, '蓝图存在同名图。')

    def edit():
        obj.modify()
        require(api(lib, 'add_function_graph')(obj, function), '创建蓝图函数失败。')
        compile_blueprint(obj)
        require(function in blueprint_names(obj, 'list_graph_names'), '蓝图函数回读失败。')
        return {'readback': {'function': function, 'compiled': True}, 'dirtyPackages': [p['path']]}
    return describe(p['path'], names, p, edit)


def guid(value):
    return ''.join(f'{value.get_editor_property(key) & 0xffffffff:08X}' for key in ('a', 'b', 'c', 'd'))


def sequencing():
    return getattr(ue, 'MovieSceneSequenceExtensions', None)


def sequence_bindings(sequence):
    return list(api(sequencing(), 'get_bindings')(sequence))


def binding_id(binding):
    return guid(ue.MovieSceneBindingExtensions.get_id(binding))


def binding_summary(sequence):
    ext = ue.MovieSceneBindingExtensions
    return [{'id': binding_id(binding), 'name': str(ext.get_name(binding)),
             'tracks': [track.get_class().get_name() for track in ext.get_tracks(binding)]}
            for binding in sequence_bindings(sequence)]


def sequence_create(p, request):
    api(sequencing(), 'get_bindings')
    return create_asset(p, request, 'sequence')


def sequence_bind(p, _):
    actor = named_actor(p['actor'])
    seq = asset(p['path'], ue.LevelSequence)
    old = binding_summary(seq)
    label = actor.get_actor_label()
    require(all(item['name'] != label for item in old), '序列已有同名绑定，请查询已有绑定。')

    def edit():
        seq.modify()
        binding = sequencing().add_possessable(seq, actor)
        identifier = binding_id(binding)
        require(any(item['id'] == identifier for item in binding_summary(seq)), 'Actor 绑定回读失败。')
        return {'readback': {'bindingId': identifier, 'actor': path_of(actor)}, 'dirtyPackages': [p['path']]}
    return describe(p['path'], {'level': map_path(), 'bindings': old}, p, edit)


def cut_state(track):
    ext = ue.MovieSceneSectionExtensions
    return [{'start': ext.get_start_frame(section), 'end': ext.get_end_frame(section)} for section in track.get_sections()]


def sequence_cut(p, _):
    seq = asset(p['path'], ue.LevelSequence)
    ext = sequencing()
    binding = sequence_binding(seq, p['bindingId'])
    world = ue.get_editor_subsystem(ue.UnrealEditorSubsystem).get_editor_world()
    require(any(isinstance(obj, ue.CameraActor) for obj in ext.locate_bound_objects(seq, binding, world)),
            '该绑定在当前关卡中未解析为相机 Actor。')
    start, end = integer(p['start'], -1000000), integer(p['end'], -1000000)
    require(end > start, '结束帧须晚于开始帧。')
    tracks = list(ext.find_tracks_by_type(seq, ue.MovieSceneCameraCutTrack))
    require(len(tracks) <= 1, '相机轨道不唯一。')
    track = tracks[0] if tracks else None
    cuts = cut_state(track) if track else []
    require(all(end <= cut['start'] or start >= cut['end'] for cut in cuts), '该范围与已有相机切换重叠。')
    camera_id = ext.get_binding_id(seq, binding)

    def edit():
        seq.modify()
        target = track or ext.add_track(seq, ue.MovieSceneCameraCutTrack)
        section = target.add_section()
        ue.MovieSceneSectionExtensions.set_range(section, start, end)
        section.set_camera_binding_id(camera_id)
        actual = ext.resolve_binding_id(seq, section.get_camera_binding_id())
        require(binding_id(actual) == p['bindingId'], '相机切换绑定回读失败。')
        return {'readback': {'cut': cut_state(target), 'bindingId': p['bindingId']}, 'dirtyPackages': [p['path']]}
    return describe(p['path'], cuts, p, edit)


def sequence_binding(seq, ident):
    matches = [binding for binding in sequence_bindings(seq) if binding_id(binding) == ident]
    require(len(matches) == 1, '序列中未找到绑定编号。')
    return matches[0]


def sequence_key(p, _):
    seq = asset(p['path'], ue.LevelSequence)
    binding = sequence_binding(seq, p['bindingId'])
    frame = integer(p['frame'], -1000000)
    values = numbers(p['location'], 3) + numbers(p['rotation'], 3) + numbers(p['scale'], 3)
    values[3:6] = [values[5], values[3], values[4]]  # UE transform channels use roll, pitch, yaw.
    binding_api, channels_api = ue.MovieSceneBindingExtensions, ue.MovieSceneSectionExtensions
    tracks = [item for item in binding_api.get_tracks(binding) if isinstance(item, ue.MovieScene3DTransformTrack)]
    sections = list(tracks[0].get_sections()) if len(tracks) == 1 else []
    require(len(tracks) <= 1 and len(sections) <= 1, '专用工具需要唯一的 Transform 轨道和段。')

    def read_channels(section):
        return [[(key.get_time().frame_number.value, plain(key.get_value())) for key in channel.get_keys()]
                for channel in channels_api.get_all_channels(section)[:9]]

    before = read_channels(sections[0]) if sections else []
    require(not any(key[0] == frame for channel in before for key in channel), '该帧已有关键帧。')

    def edit():
        seq.modify()
        track = tracks[0] if tracks else binding_api.add_track(binding, ue.MovieScene3DTransformTrack)
        section = sections[0] if sections else track.add_section()
        if sections:
            if channels_api.has_start_frame(section) and frame < channels_api.get_start_frame(section):
                channels_api.set_start_frame(section, frame)
            if channels_api.has_end_frame(section) and frame >= channels_api.get_end_frame(section):
                channels_api.set_end_frame(section, frame + 1)
        else:
            channels_api.set_range(section, frame, frame + 1)
        channels = channels_api.get_all_channels(section)[:9]
        require(len(channels) == 9, '该 Transform 段缺少九个变换通道。')
        for channel, value in zip(channels, values):
            channel.add_key(ue.FrameNumber(frame), value)
        actual = [next((value for at, value in channel if at == frame), None) for channel in read_channels(section)]
        require(all(found is not None and math.isclose(found, expected, rel_tol=1e-6, abs_tol=1e-8)
                    for found, expected in zip(actual, values)), 'Transform 关键帧回读失败。')
        return {'readback': {'frame': frame, 'values': actual, 'bindingId': p['bindingId']}, 'dirtyPackages': [p['path']]}
    return describe(p['path'], before, p, edit)


def save_packages(p, _):
    paths = p['paths']
    require(isinstance(paths, list) and 1 <= len(paths) <= 16, '请指定 1 到 16 个 /Game 包路径。')
    paths = [package(path) for path in paths]
    require(len(set(paths)) == len(paths), '保存列表存在重复包。')
    objects = [asset(path) for path in paths]
    for path, obj in zip(paths, objects):
        if isinstance(obj, ue.World):
            require(map_path() == path, '请先打开需要保存的关卡。')
            external = Path(ue.Paths.convert_relative_path_to_full(ue.Paths.project_content_dir())) / '__ExternalActors__' / path[6:]
            require(not external.exists(), '外部 Actor 关卡请通过 UE Python 使用对应的分区保存 API。')

    def edit():
        reports = []
        for obj in objects:
            if isinstance(obj, ue.MaterialInterface): reports.append(validate_material(obj))
            if isinstance(obj, ue.Blueprint):
                compile_blueprint(obj)
                reports.append({'asset': path_of(obj), 'compiled': True})
        require(ue.EditorLoadingAndSavingUtils.save_packages([obj.get_outermost() for obj in objects], False),
                'UE 保存失败，请检查包状态和源代码管理。')
        results = []
        for path in paths:
            obj = asset(path)
            saved = {'asset': path_of(obj), 'disk': state(path)}
            try:
                if isinstance(obj, ue.MaterialInterface):
                    saved['material'] = material_query(path, {'count': 12})
                elif isinstance(obj, ue.Blueprint):
                    saved['blueprint'] = query({'section': 'blueprint', 'target': path})
                elif isinstance(obj, ue.LevelSequence) and sequencing() is not None:
                    saved['sequence'] = query({'section': 'sequence', 'target': path})
            except Exception as error:
                saved['readbackDiagnostic'] = str(error)
            results.append(saved)
        require(all(item['disk'] for item in results), '保存后找不到目标包文件。')
        return {'writtenPackages': paths, 'readback': results, 'compilation': reports}
    return describe(paths, {'files': {path: state(path) for path in paths}, 'dirtyMaps': dirty_maps()}, p, edit)


def checked_string(value, limit):
    require(isinstance(value, str) and len(value) <= limit, '文本格式或长度无效。')
    return value


def same_value(actual, expected):
    if isinstance(actual, float) and type(expected) in (float, int):
        return math.isclose(actual, expected, abs_tol=1e-7, rel_tol=1e-6)
    if isinstance(actual, list) and isinstance(expected, list):
        return len(actual) == len(expected) and all(same_value(a, b) for a, b in zip(actual, expected))
    return actual == expected


def fixed(action, value):
    return lambda parameters, request: action(parameters, request, value)


# Descriptors are returned to the tool caller before it constructs an edit request.
OPERATIONS = {
    'open_level': ('path', '', fixed(level_change, False)),
    'new_level': ('path', '', fixed(level_change, True)),
    'spawn_actor': ('class label location', 'rotation mesh', spawn_actor),
    'set_transform': ('actor', 'location rotation scale', transform_actor),
    'assign_material': ('actor component slot material', '', assign_material),
    'set_camera': ('actor values', '', fixed(actor_settings, 'camera')),
    'set_light': ('actor values', '', fixed(actor_settings, 'light')),
    'set_post_process': ('actor values', '', fixed(actor_settings, 'post_process')),
    'create_material': ('path', '', fixed(create_asset, 'material')),
    'create_material_instance': ('path parent', '', fixed(create_asset, 'instance')),
    'create_subsurface_profile': ('path', '', fixed(create_asset, 'profile')),
    'set_material_parameter': ('path kind value', 'name', material_parameter),
    'create_material_node': ('path type', 'name value position', create_material_node),
    'connect_material_node': ('path from', 'to input output property', connect_material),
    'import_asset': ('path source sourceId', '', import_asset),
    'create_blueprint': ('path', 'parent', create_blueprint),
    'set_blueprint_variable': ('path name value', 'type', blueprint_variable),
    'add_blueprint_function': ('path name', '', blueprint_function),
    'create_sequence': ('path', '', sequence_create),
    'bind_sequence_actor': ('path actor', '', sequence_bind),
    'add_camera_cut': ('path bindingId start end', '', sequence_cut),
    'add_transform_key': ('path bindingId frame location rotation scale', '', sequence_key),
    'save_packages': ('paths', '', save_packages),
}


def availability():
    probes = {
        'open_level': (levels(), 'load_level'), 'new_level': (levels(), 'new_level'),
        'create_material_node': (ue.MaterialEditingLibrary, 'get_material_expressions'),
        'connect_material_node': (ue.MaterialEditingLibrary, 'get_material_expressions'),
        'create_blueprint': (blueprint_api(), 'create_blueprint_asset_with_parent'),
        'set_blueprint_variable': (blueprint_api(), 'list_member_variable_names'),
        'add_blueprint_function': (blueprint_api(), 'list_graph_names'),
        'create_sequence': (sequencing(), 'get_bindings'),
        'bind_sequence_actor': (sequencing(), 'add_possessable'),
        'add_camera_cut': (sequencing(), 'get_binding_id'),
        'add_transform_key': (getattr(ue, 'MovieSceneSectionExtensions', None), 'get_all_channels'),
    }
    return {operation: hasattr(*probes[operation]) if operation in probes else True for operation in OPERATIONS}


def capabilities():
    live = availability()
    return {'ueVersion': ue.SystemLibrary.get_engine_version(), 'level': map_path(),
            'apis': {'BlueprintEditorLibrary': blueprint_api() is not None,
                     'SequencerScripting': sequencing() is not None,
                     'LevelSequenceEditor': hasattr(ue, 'LevelSequenceEditorSubsystem'),
                     'MaterialEditingLibrary': hasattr(ue, 'MaterialEditingLibrary'),
                     'Interchange': hasattr(ue, 'InterchangeManager')},
            'operations': {key: {'available': live[key], 'required': required.split(), 'optional': optional.split()}
                           for key, (required, optional, _) in OPERATIONS.items()},
            'values': {'actorClasses': list(ACTORS), 'cameraProperties': list(CAMERA), 'lightProperties': list(LIGHT),
                       'postProcessProperties': list(POST), 'parameterKinds': list(PARAMETERS), 'materialNodes': list(NODES),
                       'materialProperties': list(PINS), 'blueprintTypes': ['bool', 'int', 'real', 'string'],
                       'blueprintParents': ['actor', 'pawn', 'actor_component'], 'importSources': ['pix', 'local'],
                       'coordinates': 'location in cm, rotation [pitch,yaw,roll] in degrees, colors linear RGBA',
                       'sequenceFrames': 'display-rate frames, cut end exclusive'},
            'guide': 'Use exact actor and component object paths from actors. Preview, apply, then explicitly save dirty packages.'}


def mesh_details(component):
    mesh = (component.get_editor_property('static_mesh') if isinstance(component, ue.StaticMeshComponent) else
            component.get_skeletal_mesh_asset() if isinstance(component, ue.SkeletalMeshComponent) else None)
    return {'path': path_of(component), 'class': component.get_class().get_name(), 'mesh': path_of(mesh),
            'slots': [{'index': index, 'name': str(slot), 'material': path_of(component.get_material(index))}
                      for index, slot in enumerate(component.get_material_slot_names())]}


def actor_page(arguments):
    query = arguments.get('query', '').casefold()
    actors = sorted((actor for actor in actor_tools().get_all_level_actors()
                     if not query or query in (actor.get_actor_label() + ' ' + path_of(actor)).casefold()), key=path_of)
    offset, count = arguments.get('offset', 0), arguments.get('count', 12)
    return {'level': map_path(), 'total': len(actors), 'nextOffset': offset + count if offset + count < len(actors) else None,
            'actors': [{'path': path_of(actor), 'label': actor.get_actor_label(), 'class': actor.get_class().get_name(),
                        'transform': moved(actor), 'components': [mesh_details(component) if isinstance(component, ue.MeshComponent)
                          else {'path': path_of(component), 'class': component.get_class().get_name()}
                          for component in actor.get_components_by_class(ue.ActorComponent)][:32]}
                       for actor in actors[offset:offset + count]]}


def material_query(target, arguments):
    obj = asset(target, ue.MaterialInterface)
    lib = ue.MaterialEditingLibrary
    offset, count = arguments.get('offset', 0), arguments.get('count', 32)
    if isinstance(obj, ue.Material):
        nodes = material_nodes(obj)
        return {'asset': path_of(obj), 'total': len(nodes), 'nextOffset': offset + count if offset + count < len(nodes) else None,
                'nodes': [{'path': path_of(node), 'class': node.get_class().get_name()} for node in nodes[offset:offset + count]]}
    require(isinstance(obj, ue.MaterialInstanceConstant), '请选择普通材质或常量材质实例。')
    parameters = [(kind, stem, str(param)) for kind, stem in PARAMETERS.items() if kind != 'profile'
                  for param in api(lib, f'get_{stem}_parameter_names')(obj)]
    return {'asset': path_of(obj), 'parent': path_of(obj.get_editor_property('parent')),
            'profile': path_of(obj.get_editor_property('subsurface_profile')),
            'overrideProfile': obj.get_editor_property('override_subsurface_profile'),
            'parameters': [{'name': param, 'kind': kind,
                            'value': plain(api(lib, f'get_material_instance_{stem}_parameter_value')(obj, param))}
                           for kind, stem, param in parameters[offset:offset + count]],
            'nextOffset': offset + count if offset + count < len(parameters) else None}


def query(arguments):
    section = arguments['section']
    if section == 'capabilities': return capabilities()
    if section == 'level':
        return {'level': map_path(), 'dirtyMaps': dirty_maps(),
                'playInEditor': levels().is_in_play_in_editor()}
    if section == 'actors': return actor_page(arguments)
    target = arguments.get('target')
    if section == 'material': return material_query(target, arguments)
    if section == 'blueprint':
        obj = asset(target, ue.Blueprint)
        names = blueprint_names(obj, 'list_member_variable_names', False)
        defaults = ue.get_default_object(api(blueprint_api(), 'generated_class')(obj))
        variables = []
        offset, count = arguments.get('offset', 0), arguments.get('count', 24)
        for var in names[offset:offset + count]:
            try: variables.append({'name': var, 'default': plain(defaults.get_editor_property(var))})
            except Exception: variables.append({'name': var})
        return {'asset': path_of(obj), 'graphs': blueprint_names(obj, 'list_graph_names'), 'variables': variables,
                'nextOffset': offset + count if offset + count < len(names) else None}
    if section == 'sequence':
        obj = asset(target, ue.LevelSequence)
        ext = sequencing()
        tracks = ext.find_tracks_by_type(obj, ue.MovieSceneCameraCutTrack)
        return {'asset': path_of(obj), 'bindings': binding_summary(obj), 'cameraCuts': [cut_state(track) for track in tracks],
                'displayRate': plain(ext.get_display_rate(obj))}
    raise ValueError(f'未知 UE 查询：{section}')


def execute(request):
    arguments = request['arguments']
    if request['operation'] == 'query': return query(arguments)
    operation = arguments['operation']
    require(operation in OPERATIONS, '未知 UE 编辑。请用 capabilities 查询可用操作及参数。')
    require(availability()[operation], '当前 UE 缺少此操作的 API。')
    require(not levels().is_in_play_in_editor(), '请先退出 Play In Editor。')
    required, optional, prepare = OPERATIONS[operation]
    params = arguments['parameters']
    require(isinstance(params, dict) and set(required.split()) <= params.keys() <= set((required + ' ' + optional).split()),
            f'参数无效。必填 {required}，可选 {optional}。')
    change, apply = prepare(params, request)
    preview = {'operation': operation, 'change': change, 'level': map_path(), 'projectId': arguments['projectId']}
    evidence = {'preview': preview, 'parameters': params, 'editorPid': os.getpid(), 'project': request['project']}
    digest = hashlib.sha256(json.dumps(evidence, sort_keys=True, allow_nan=False, ensure_ascii=True).encode('utf-8')).hexdigest().upper()
    if request['operation'] == 'edit-preview': return {**preview, 'previewToken': digest}
    require(arguments.get('previewToken') == digest, 'UE 预览已过期或目标已变化，请重新预览。')
    if operation in ('open_level', 'new_level', 'save_packages'):
        result = apply()
    else:
        with ue.ScopedEditorTransaction('PIX ' + operation.replace('_', ' ')):
            result = apply()
    return {**preview, **result}
