import json
import os
import contextlib
import hashlib
import io
import runpy
import traceback
from pathlib import Path

import unreal as ue


def require(condition, message):
    if not condition:
        raise ValueError(message)


def canonical(path):
    return os.path.normcase(os.path.realpath(path))


def object_path(package):
    return f'{package}.{package.rsplit("/", 1)[1]}'


def package_of(obj):
    return obj.get_outermost().get_path_name() if obj else None


def load_asset(package, expected_type):
    asset = ue.load_object(None, object_path(package))
    require(isinstance(asset, expected_type) and package_of(asset).casefold() == package.casefold(),
            f'无法加载源资产或资产类型不符：{package}')
    return asset


def content_path(package):
    root = Path(ue.Paths.convert_relative_path_to_full(ue.Paths.project_content_dir()))
    path = root.joinpath(*package.removeprefix('/Game/').split('/'))
    require(os.path.commonpath([canonical(root), canonical(path)]) == canonical(root),
            f'资产位置超出工程 Content：{package}')
    return path


def has_external_content(level):
    return any(content_path(f'/Game/{folder}/{level.removeprefix("/Game/")}').exists()
               for folder in ('__ExternalActors__', '__ExternalObjects__'))


def slots(world):
    prefix = world.get_path_name() + ':'
    for actor in ue.ObjectIterator(ue.Actor):
        path = actor.get_path_name()
        if not path.startswith(prefix):
            continue
        for component in actor.get_components_by_class(ue.MeshComponent):
            relative = component.get_path_name().removeprefix(prefix)
            for index, material in enumerate(component.get_materials()):
                yield relative, index, actor, component, material


def profile_of(material):
    if isinstance(material, ue.MaterialInstance):
        if not overrides_profile(material):
            return None
    elif not isinstance(material, ue.Material):
        return None
    return material.get_editor_property('subsurface_profile')


def overrides_profile(material):
    return isinstance(material, ue.MaterialInstance) and material.get_editor_property('override_subsurface_profile')


def material_chain(material):
    seen = set()
    while material and material.get_path_name() not in seen:
        path = material.get_path_name()
        seen.add(path)
        profile = profile_of(material)
        yield {'objectPath': path, 'package': package_of(material),
               'class': material.get_class().get_name(), 'profile': package_of(profile),
               'profileOverride': overrides_profile(material)}
        material = material.get_editor_property('parent') if isinstance(material, ue.MaterialInstance) else None


def effective_profile(chain):
    for node in chain[:-1]:
        if node['profileOverride']:
            return node['profile'] or chain[-1]['profile']
    return chain[-1]['profile'] if chain else None


def mesh_of(component):
    if isinstance(component, ue.StaticMeshComponent):
        return component.get_editor_property('static_mesh')
    if isinstance(component, ue.SkeletalMeshComponent):
        return component.get_skeletal_mesh_asset()
    return None


def inspect_level(level, arguments):
    world = load_asset(level, ue.World)
    query = arguments.get('query', '').casefold()
    offset = arguments.get('offset', 0)
    count = arguments.get('count', 16)
    rows, chains = [], {}
    for _, index, actor, component, material in slots(world):
        mesh = mesh_of(component)
        label = actor.get_actor_label()
        key = material.get_path_name() if material else None
        if key not in chains:
            chains[key] = list(material_chain(material))
        chain = chains[key]
        names = tuple(str(name) for name in component.get_material_slot_names())
        row = {'actor': actor.get_path_name(), 'actorLabel': label, 'component': component.get_path_name(),
               'mesh': mesh.get_path_name() if mesh else None, 'slotIndex': index,
               'slotName': names[index] if index < len(names) else None, 'materialChain': chain,
               'effectiveSubsurfaceProfile': effective_profile(chain)}
        if not query or query in json.dumps(row, ensure_ascii=False).casefold():
            rows.append(row)
    rows.sort(key=lambda row: (row['component'], row['slotIndex']))
    return {'level': level, 'coverage': 'loaded persistent-level mesh components',
            'externalContent': has_external_content(level), 'total': len(rows),
            'slots': rows[offset:offset + count], 'nextOffset': offset + count if offset + count < len(rows) else None}


def targets(level, arguments):
    world = load_asset(level, ue.World)
    require(not has_external_content(level), '当前只支持复制不使用外部 Actor 或对象的关卡。')
    destination = arguments['destinationLevel']
    folder = destination.rsplit('/', 1)[0]
    selected = (ue.Material, ue.MaterialInstanceConstant, ue.SubsurfaceProfile)
    sources = [(load_asset(asset, selected), f'{folder}/{asset.rsplit("/", 1)[1]}') for asset in arguments['assets']]
    pairs = [(world, destination), *sources]
    require(len({target.casefold() for _, target in pairs}) == len(pairs), '复制目标存在重名。')
    registry = ue.AssetRegistryHelpers.get_asset_registry()
    for target in [*(target for _, target in pairs), destination + '_BuiltData']:
        path = content_path(target)
        require(not (os.path.lexists(path.with_suffix('.uasset')) or os.path.lexists(path.with_suffix('.umap'))
                     or registry.get_assets_by_package_name(target) or ue.find_object(None, object_path(target))),
                f'目标资产已存在：{target}')
    require(not has_external_content(destination), f'目标关卡已存在外部 Actor 或对象：{destination}')

    source_slots = {}
    for relative, index, _, _, material in slots(world):
        source_slots[relative, index] = package_of(material)
    source_assets = {package_of(asset): asset for asset, _ in sources}
    reachable = set()
    pending = list(set(source_slots.values()) & source_assets.keys())
    while pending:
        package = pending.pop()
        if package in reachable:
            continue
        reachable.add(package)
        asset = source_assets[package]
        parent = asset.get_editor_property('parent') if isinstance(asset, ue.MaterialInstance) else None
        pending.extend(dependency for dependency in (package_of(parent), package_of(profile_of(asset)))
                       if dependency in source_assets)
    unused = source_assets.keys() - reachable
    require(not unused, '所选资产无法通过复制后的材质槽引用。请检查是否遗漏引用它的材质或实例：' + ', '.join(sorted(unused)))
    replacement = {package_of(asset): target for asset, target in sources}
    plan = {'sourceLevel': level, 'destinationLevel': destination,
            'copies': [{'source': package_of(asset), 'target': target} for asset, target in pairs],
            'meshSlotsToRebind': sum(package in replacement for package in source_slots.values())}
    return pairs, source_slots, replacement, plan


def copy_level(level, arguments, apply):
    pairs, source_slots, replacements, plan = targets(level, arguments)
    if not apply:
        return plan

    tools = ue.AssetToolsHelpers.get_asset_tools()
    copies, new_paths, expected_dependencies = {}, {}, {}
    saved = False
    try:
        for original, target in pairs:
            folder, name = target.rsplit('/', 1)
            duplicate = tools.duplicate_asset(name, folder, original)
            require(duplicate and package_of(duplicate) == target, f'复制失败：{target}')
            copies[package_of(original)] = duplicate
            new_paths[target] = content_path(target).with_suffix('.umap' if isinstance(duplicate, ue.World) else '.uasset')
        for original, target in pairs[1:]:
            duplicate = copies[package_of(original)]
            if isinstance(duplicate, ue.MaterialInstanceConstant):
                parent = original.get_editor_property('parent')
                if package_of(parent) in copies:
                    new_parent = copies[package_of(parent)]
                    ue.MaterialEditingLibrary.set_material_instance_parent(duplicate, new_parent)
                    require(duplicate.get_editor_property('parent') == new_parent, f'父材质回读失败：{target}')
                    expected_dependencies.setdefault(target, set()).add(package_of(new_parent))
            profile = profile_of(original)
            if package_of(profile) in copies:
                new_profile = copies[package_of(profile)]
                duplicate.set_editor_property('subsurface_profile', new_profile)
                require(profile_of(duplicate) == new_profile, f'Subsurface Profile 回读失败：{target}')
                expected_dependencies.setdefault(target, set()).add(package_of(new_profile))

        world = copies[package_of(pairs[0][0])]
        actual = {}
        for relative, index, _, component, material in slots(world):
            package = package_of(material)
            if package in replacements:
                component.set_material(index, copies[package])
                expected_dependencies.setdefault(plan['destinationLevel'], set()).add(replacements[package])
            actual[relative, index] = package_of(component.get_material(index))
        require(actual == {slot: replacements.get(package, package) for slot, package in source_slots.items()},
                '复制关卡的材质槽回读与预览不一致。')

        packages = [asset.get_outermost() for asset in copies.values()]
        built_data = plan['destinationLevel'] + '_BuiltData'
        registry = ue.AssetRegistryHelpers.get_asset_registry()
        for asset in registry.get_assets_by_package_name(built_data):
            if built_asset := asset.get_asset():
                packages.append(built_asset.get_outermost())
                new_paths[built_data] = content_path(built_data).with_suffix('.uasset')
                break
        saved = True
        require(ue.EditorLoadingAndSavingUtils.save_packages(packages, False), 'UE 保存部分或全部复制资产失败。')
        require(all(path.is_file() for path in new_paths.values()), '部分复制资产未落盘。')
        registry.scan_files_synchronous([str(path) for path in new_paths.values()], True)
        options = ue.AssetRegistryDependencyOptions(include_soft_package_references=False, include_hard_package_references=True,
                                                   include_searchable_names=False, include_soft_management_references=False,
                                                   include_hard_management_references=False)
        for target, expected in expected_dependencies.items():
            actual_dependencies = {str(dep) for dep in registry.get_dependencies(target, options) or []}
            require(expected <= actual_dependencies, f'保存后的资产依赖回读失败：{target}')
        return {**plan, 'writtenPackages': list(new_paths), 'verifiedReferences': True}
    except Exception as error:
        if copies and not saved:
            try:
                ue.get_editor_subsystem(ue.EditorAssetSubsystem).delete_loaded_assets(list(copies.values()))
            except Exception as cleanup_error:
                ue.log_warning(str(cleanup_error))
        return {**plan, 'status': 'error', 'diagnostic': str(error),
                'writtenPackages': [target for target, path in new_paths.items() if path.is_file()],
                'remainingPackages': [target for target in new_paths if ue.find_object(None, object_path(target))]}


class ScriptOutput(io.TextIOBase):
    def __init__(self):
        self.parts = []
        self.size = 0

    def write(self, text):
        remaining = max(0, 16000 - self.size)
        if remaining:
            self.parts.append(text[:remaining])
        self.size += len(text)
        return len(text)

    def readback(self):
        return ''.join(self.parts) + ('\n[output truncated]' if self.size > 16000 else '')


def run_python(request_path, arguments):
    file = request_path.with_name('user-script.py')
    code = file.read_bytes()
    require(hashlib.sha256(code).hexdigest().upper() == arguments['scriptSha256'], '脚本内容与作业记录不符。')
    out, err = ScriptOutput(), ScriptOutput()
    data = {'purpose': arguments['purpose'], 'script': file.name, 'scriptSha256': arguments['scriptSha256']}
    scope = {'__name__': '__main__', '__file__': str(file), 'unreal': ue, 'result': None}
    try:
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
            exec(compile(code, str(file), 'exec'), scope)
        encoded = json.dumps(scope['result'], ensure_ascii=False, allow_nan=False)
        require(len(encoded.encode('utf-8')) <= 64 * 1024, '脚本已执行，result 超过 64 KiB。请查询 UE 状态。')
        data['result'] = scope['result']
    except BaseException:
        data.update({'status': 'error', 'diagnostic': traceback.format_exc()[-6000:]})
    return {**data, 'stdout': out.readback(), 'stderr': err.readback()}


def main(request_path):
    request = json.loads(request_path.read_text(encoding='utf-8'))
    arguments = request['arguments']
    try:
        require(canonical(ue.Paths.convert_relative_path_to_full(ue.Paths.get_project_file_path())) == canonical(request['project']),
                '运行中的 UE 工程与 PIX 绑定项目不一致。')
        operation = request['operation']
        if operation == 'python':
            result = run_python(request_path, arguments)
        elif operation in ('query', 'edit-preview', 'edit-apply'):
            adapter = runpy.run_path(str(request_path.with_name('editor_operations.py')))
            result = adapter['execute'](request)
        elif operation == 'inspect':
            result = inspect_level(arguments['level'], arguments)
        else:
            require(operation in ('preview', 'apply'), '未知 UE 操作。')
            result = copy_level(arguments['level'], arguments, operation == 'apply')
    except Exception as error:
        result = {'status': 'error', 'diagnostic': str(error)}
    receipt = request_path.with_name('live-receipt.json')
    pending = receipt.with_suffix('.pending')
    pending.write_text(json.dumps({'status': 'ok', **result, 'nonce': request['nonce']}, ensure_ascii=False), encoding='utf-8')
    pending.replace(receipt)


main(Path(request_file))
