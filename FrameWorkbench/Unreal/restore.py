"""Build and render a PIX restoration in the project opened by Unreal Editor."""
import array
import hashlib
import json
import os
import traceback
from pathlib import Path

import unreal as ue


CAMERA_LABEL = "PIX Restoration Camera"
FUNCTION_INPUTS = {"float": "FUNCTION_INPUT_SCALAR", "float2": "FUNCTION_INPUT_VECTOR2",
                   "float3": "FUNCTION_INPUT_VECTOR3", "float4": "FUNCTION_INPUT_VECTOR4",
                   "texture2d": "FUNCTION_INPUT_TEXTURE2D"}
CUSTOM_OUTPUTS = {"float": "CMOT_FLOAT1", "float2": "CMOT_FLOAT2",
                  "float3": "CMOT_FLOAT3", "float4": "CMOT_FLOAT4"}
MATERIAL_PINS = {"baseColor": "MP_BASE_COLOR", "metallic": "MP_METALLIC", "specular": "MP_SPECULAR",
                 "roughness": "MP_ROUGHNESS", "normal": "MP_NORMAL", "emissive": "MP_EMISSIVE_COLOR",
                 "ambientOcclusion": "MP_AMBIENT_OCCLUSION"}
BUILTINS = {"uv0": "TextureCoordinate", "worldPosition": "WorldPosition",
            "pixelNormal": "PixelNormalWS", "cameraVector": "CameraVectorWS"}


def require(value, message):
    if not value:
        raise RuntimeError(message)
    return value


def set_prop(obj, name, value):
    obj.set_editor_property(name, value)
    return obj


def assets():
    return ue.get_editor_subsystem(ue.EditorAssetSubsystem)


def actors():
    return ue.get_editor_subsystem(ue.EditorActorSubsystem)


def create(folder, name, cls, factory):
    return require(ue.AssetToolsHelpers.get_asset_tools().create_asset(name, folder, cls, factory()),
                   f"Could not create {folder}/{name}")


def save(asset):
    require(assets().save_loaded_asset(asset, only_if_is_dirty=False), f"Could not save {asset.get_path_name()}")
    return asset


def expression(graph, suffix, x, y):
    cls = getattr(ue, "MaterialExpression" + suffix)
    edit = ue.MaterialEditingLibrary
    if isinstance(graph, ue.MaterialFunction):
        return require(edit.create_material_expression_in_function(graph, cls, x, y), f"Could not create {suffix}")
    return require(edit.create_material_expression(graph, cls, x, y), f"Could not create {suffix}")


def connect(source, destination, pin):
    require(ue.MaterialEditingLibrary.connect_material_expressions(source, "", destination, pin),
            f"Could not connect {destination.get_name()}.{pin}")


def make_function(root, material_id, spec):
    function = create(root + "/Materials/Functions", f"MF_{material_id}_{spec['id']}",
                      ue.MaterialFunction, ue.MaterialFunctionFactoryNew)
    names = []
    nodes = []
    for index, item in enumerate(spec["inputs"]):
        node = expression(function, "FunctionInput", -460, index * 120)
        set_prop(node, "input_name", item["name"])
        set_prop(node, "input_type", getattr(ue.FunctionInputType, FUNCTION_INPUTS[item["type"]]))
        set_prop(node, "sort_priority", index)
        if item["type"] == "texture2d":
            preview = expression(function, "TextureObject", -740, index * 120)
            set_prop(preview, "texture", require(ue.load_asset("/Engine/EngineResources/DefaultTexture"),
                                                 "Default preview texture could not be loaded"))
            connect(preview, node, "")
        names.append(item["name"])
        nodes.append(node)

    custom = expression(function, "Custom", -80, 0)
    set_prop(custom, "description", spec["id"])
    set_prop(custom, "code", spec["code"])
    set_prop(custom, "output_type", getattr(ue.CustomMaterialOutputType, CUSTOM_OUTPUTS[spec["output"]]))
    set_prop(custom, "inputs", [set_prop(ue.CustomInput(), "input_name", name) for name in names])
    for name, node in zip(names, nodes):
        connect(node, custom, name)
    output = expression(function, "FunctionOutput", 300, 0)
    set_prop(output, "output_name", "Result")
    connect(custom, output, "")
    ue.MaterialEditingLibrary.update_material_function(function)
    return save(function)


def make_material(root, spec, textures):
    folder = root + "/Materials"
    material_id = spec["id"]
    material = create(folder, "M_" + material_id, ue.Material, ue.MaterialFactoryNew)
    set_prop(material, "shading_model", ue.MaterialShadingModel.MSM_UNLIT if spec["shading"] == "unlit"
             else ue.MaterialShadingModel.MSM_DEFAULT_LIT)
    set_prop(material, "two_sided", spec.get("twoSided", False))
    nodes = {}
    for index, item in enumerate(spec.get("parameters", [])):
        name, kind = item["name"], item["type"]
        y = index * 120
        if kind == "scalar":
            node = expression(material, "ScalarParameter", -900, y)
            set_prop(node, "default_value", item["scalar"])
        elif kind == "vector":
            node = expression(material, "VectorParameter", -900, y)
            set_prop(node, "default_value", ue.LinearColor(*item["vector"], 1.0))
        else:
            texture, role = textures[item["texture"]]
            node = expression(material, "TextureObjectParameter", -900, y)
            set_prop(node, "texture", texture)
            sampler = {"color": "SAMPLERTYPE_COLOR", "linear": "SAMPLERTYPE_LINEAR_COLOR",
                       "normal": "SAMPLERTYPE_NORMAL"}[role]
            set_prop(node, "sampler_type", getattr(ue.MaterialSamplerType, sampler))
        nodes["parameter:" + name] = set_prop(node, "parameter_name", name)

    functions = spec.get("functions", [])
    references = set(spec["pins"].values())
    references.update(item["from"] for function in functions for item in function["inputs"])
    for name in sorted(references.intersection(BUILTINS)):
        nodes[name] = expression(material, BUILTINS[name], -900, len(nodes) * 120)

    for index, spec_function in enumerate(functions):
        function = make_function(root, material_id, spec_function)
        node = expression(material, "MaterialFunctionCall", -460 + (index % 3) * 290, (index // 3) * 250)
        node.set_material_function(function)
        for item in spec_function["inputs"]:
            connect(nodes[item["from"]], node, item["name"])
        nodes["function:" + spec_function["id"]] = node

    edit = ue.MaterialEditingLibrary
    for pin, source in spec["pins"].items():
        require(edit.connect_material_property(nodes[source], "", getattr(ue.MaterialProperty, MATERIAL_PINS[pin])),
                f"Could not connect {material_id}.{pin}")
    edit.recompile_material(material)
    save(material)
    instance = create(folder + "/Instances", "MI_" + material_id, ue.MaterialInstanceConstant,
                      ue.MaterialInstanceConstantFactoryNew)
    edit.set_material_instance_parent(instance, material)
    edit.update_material_instance(instance)
    return save(instance)


def file_hash(path):
    with path.open("rb") as stream:
        return hashlib.file_digest(stream, "sha256").hexdigest().upper()


def import_asset(request, directory, export_id, folder, name, asset_type):
    entry = request["files"][export_id]
    path = directory / "Inputs" / entry["file"]
    require(file_hash(path) == entry["sha256"], f"PIX input changed: {export_id}")
    task = ue.AssetImportTask()
    for key, value in {"filename": str(path), "destination_path": folder, "destination_name": name,
                       "automated": True, "replace_existing": False, "save": False}.items():
        set_prop(task, key, value)
    ue.AssetToolsHelpers.get_asset_tools().import_asset_tasks([task])
    imported = [item for item in task.get_objects() if isinstance(item, asset_type)]
    require(len(imported) == 1, f"{name} must import exactly one {asset_type.__name__}")
    return imported[0]


def import_texture(request, directory, root, item):
    texture = import_asset(request, directory, item["exportId"], root + "/Textures", "T_" + item["id"], ue.Texture2D)
    role = item["role"]
    set_prop(texture, "compression_settings", getattr(ue.TextureCompressionSettings, {
        "color": "TC_DEFAULT", "linear": "TC_MASKS", "normal": "TC_NORMALMAP"}[role]))
    set_prop(texture, "srgb", role == "color")
    for key, field in (("addressX", "address_x"), ("addressY", "address_y")):
        if key in item:
            set_prop(texture, field, getattr(ue.TextureAddress, "TA_" + item[key].upper()))
    if "filter" in item:
        set_prop(texture, "filter", getattr(ue.TextureFilter, "TF_" + item["filter"].upper()))
    return save(texture), role


def spawn(cls, label, spec):
    roll, pitch, yaw = spec.get("rotation", [0, 0, 0])
    actor = require(actors().spawn_actor_from_class(cls, ue.Vector(*spec.get("location", [0, 0, 0])),
                                                   ue.Rotator(roll=roll, pitch=pitch, yaw=yaw)),
                    f"Could not spawn {label}")
    actor.set_actor_label(label)
    if "scale" in spec:
        actor.set_actor_scale3d(ue.Vector(*spec["scale"]))
    return actor


def add_lights(recipe):
    classes = {"directional": ue.DirectionalLight, "point": ue.PointLight, "spot": ue.SpotLight}
    for spec in recipe.get("lights", []):
        light = spawn(classes[spec["type"]], spec["id"], spec)
        component = light.get_component_by_class(ue.LightComponent)
        component.set_intensity(spec["intensity"])
        component.set_light_color(ue.LinearColor(*spec.get("color", [1, 1, 1]), 1.0))
        component.set_cast_shadows(spec.get("castShadows", True))
        if spec["type"] in ("point", "spot") and "attenuationRadius" in spec:
            component.set_attenuation_radius(spec["attenuationRadius"])
        if spec["type"] == "spot" and "outerCone" in spec:
            component.set_outer_cone_angle(spec["outerCone"])


def exposure(settings, compensation):
    for field, value in {"auto_exposure_method": ue.AutoExposureMethod.AEM_MANUAL,
                         "auto_exposure_apply_physical_camera_exposure": False,
                         "auto_exposure_bias": compensation}.items():
        set_prop(settings, "override_" + field, True)
        set_prop(settings, field, value)
    return settings


def capabilities():
    return {
        "engine": ue.SystemLibrary.get_engine_version(),
        "interchange": hasattr(ue, "InterchangeManager"),
        "interchangeImportEnabled": ue.SystemLibrary.get_console_variable_bool_value("Interchange.FeatureFlags.Import.Enable"),
        "materialFunctions": hasattr(ue.MaterialEditingLibrary, "create_material_expression_in_function"),
        "sceneCapture": hasattr(ue.SceneCaptureComponent2D, "capture_scene"),
        "exr": hasattr(ue, "ImageWriteBlueprintLibrary") and hasattr(ue.SceneCaptureSource, "SCS_FINAL_COLOR_HDR"),
        "rendererCVars": {name: ue.SystemLibrary.get_console_variable_int_value(name) for name in
                          ("r.Nanite", "r.DynamicGlobalIlluminationMethod", "r.Shadow.Virtual.Enable",
                           "r.AntiAliasingMethod")},
    }


def finish_material_compilation():
    materials = {}
    for actor in actors().get_all_level_actors():
        for component in actor.get_components_by_class(ue.StaticMeshComponent):
            for slot in range(component.get_num_materials()):
                material = component.get_material(slot)
                if material:
                    materials[material.get_path_name()] = material
    for path, material in materials.items():
        stats = ue.MaterialEditingLibrary.get_statistics(material)
        require(stats.num_pixel_shader_instructions > 0, f"No compiled pixel shader for {path}")


def render(camera, recipe, directory):
    finish_material_compilation()
    world = ue.get_editor_subsystem(ue.UnrealEditorSubsystem).get_editor_world()
    view = spawn(ue.SceneCapture2D, "PIX temporary RT", {})
    output = []
    width, height = int(recipe.get("width", 512)), int(recipe.get("height", 512))
    try:
        view.set_actor_location_and_rotation(camera.get_actor_location(), camera.get_actor_rotation(), False, False)
        component = view.get_component_by_class(ue.SceneCaptureComponent2D)
        for field, value in {"capture_every_frame": False, "capture_on_movement": False,
                             "always_persist_rendering_state": True, "post_process_blend_weight": 1.0,
                             "fov_angle": camera.get_component_by_class(ue.CameraComponent).field_of_view}.items():
            set_prop(component, field, value)
        settings = exposure(component.get_editor_property("post_process_settings"), recipe.get("exposure", 0))
        set_prop(component, "post_process_settings", settings)
        for mode in recipe.get("outputs", ["final", "hdr"]):
            hdr = mode == "hdr"
            file = directory / ("restoration.exr" if hdr else "restoration.png")
            target_format = "RTF_RGBA16F" if hdr else "RTF_RGBA8_SRGB"
            capture_source = "SCS_FINAL_COLOR_HDR" if hdr else "SCS_FINAL_COLOR_LDR"
            target = require(ue.RenderingLibrary.create_render_target2d(
                world, width, height, getattr(ue.TextureRenderTargetFormat, target_format)), "Could not allocate the render target")
            set_prop(component, "texture_target", target)
            set_prop(component, "capture_source", getattr(ue.SceneCaptureSource, capture_source))
            component.capture_scene()
            ue.RenderingLibrary.export_render_target(world, target, str(directory), file.name)
            magic = bytes.fromhex("762f3101" if hdr else "89504e470d0a1a0a")
            with file.open("rb") as stream:
                require(stream.read(len(magic)) == magic, f"Unexpected {mode} render file format")
            output.append({"file": file.name, "sha256": file_hash(file), "mode": mode,
                           "captureSource": capture_source, "format": target_format, "width": width, "height": height})
    finally:
        actors().destroy_actor(view)
    return output


def comparison_render(request, directory):
    level = request["level"]
    spec = request["recipe"]
    width, height = request["width"], request["height"]
    ue.log("PIX comparison loading saved level")
    require(ue.get_editor_subsystem(ue.LevelEditorSubsystem).load_level(level), f"Could not open saved level {level}")
    candidates = [actor for actor in actors().get_all_level_actors() if isinstance(actor, ue.CameraActor)]
    name = spec.get("camera")
    cameras = [actor for actor in candidates if name is None or name in
               (actor.get_name(), actor.get_actor_label(), actor.get_path_name())]
    require(len(cameras) == 1, "Select one saved camera by name or path. Candidates: " +
            ", ".join(actor.get_path_name() for actor in candidates[:10]))
    camera = cameras[0]
    lens = camera.get_component_by_class(ue.CameraComponent)
    aspect = lens.get_editor_property("aspect_ratio")
    require(not lens.get_editor_property("constrain_aspect_ratio") or abs(aspect / (width / height) - 1) < 0.005,
            f"Camera aspect {aspect} does not match reference dimensions {width}x{height}.")

    world = ue.get_editor_subsystem(ue.UnrealEditorSubsystem).get_editor_world()
    stage = spec["stage"]
    capture, format_name = {
        "display-srgb": ("SCS_FINAL_COLOR_LDR", "RTF_RGBA8_SRGB"),
        "scene-linear": ("SCS_SCENE_COLOR_HDR_NO_ALPHA", "RTF_RGBA32F"),
        "final-linear": ("SCS_FINAL_COLOR_HDR", "RTF_RGBA32F"),
    }[stage]
    display = stage == "display-srgb"
    compensation = spec.get("exposureBiasTenths", 0) / 10
    warmup = spec.get("warmupCaptures", 4)
    target = require(ue.RenderingLibrary.create_render_target2d(world, width, height,
                     getattr(ue.TextureRenderTargetFormat, format_name)), "Could not allocate comparison render target")
    view = spawn(ue.SceneCapture2D, "PIX temporary comparison RT", {})
    try:
        location, rotation = lens.get_world_location(), lens.get_world_rotation()
        view.set_actor_location_and_rotation(location, rotation, False, False)
        component = view.get_component_by_class(ue.SceneCaptureComponent2D)
        for field, value in {
            "capture_every_frame": False, "capture_on_movement": False, "always_persist_rendering_state": True,
            "projection_type": lens.get_editor_property("projection_mode"), "ortho_width": lens.ortho_width,
            "fov_angle": lens.field_of_view, "texture_target": target,
            "capture_source": getattr(ue.SceneCaptureSource, capture), "post_process_blend_weight": 1.0,
        }.items():
            set_prop(component, field, value)
        settings = (lens.get_editor_property("post_process_settings")
                    if lens.get_editor_property("post_process_blend_weight") > 0 else component.post_process_settings)
        set_prop(component, "post_process_settings", exposure(settings, compensation))
        for _ in range(warmup + 1):
            component.capture_scene()
        file = directory / ("observed.png" if display else "observed.rgba32f")
        if display:
            ue.RenderingLibrary.export_render_target(world, target, str(directory), file.name)
        else:
            pixels = ue.RenderingLibrary.read_render_target_raw(world, target, normalize=False)
            require(pixels is not None and len(pixels) == width * height, "Incomplete linear UE readback")
            rgb = array.array("f", (value for pixel in pixels for value in (pixel.r, pixel.g, pixel.b, pixel.a)))
            with file.open("xb") as stream:
                rgb.tofile(stream)
        require(file.is_file() and file.stat().st_size > 0, "UE did not write a comparison image")
        return {"level": level, "observation": {"file": file.name, "sha256": file_hash(file), "stage": stage,
                "width": width, "height": height, "camera": camera.get_path_name(), "captureSource": capture,
                "format": format_name, "fov": lens.field_of_view, "position": [location.x, location.y, location.z],
                "rotation": [rotation.pitch, rotation.yaw, rotation.roll], "exposureBias": compensation,
                "warmupCaptures": warmup, "temporalState": "static-scene-capture"}}
    finally:
        actors().destroy_actor(view)


def execute(request, directory):
    require(os.path.samefile(request["project"], ue.Paths.convert_relative_path_to_full(ue.Paths.get_project_file_path())),
            "Unreal Editor opened a different project")
    caps = capabilities()
    require(caps["engine"].split("-")[0] == request["engine"], "The running UE version differs from the selected editor")
    if request["kind"] == "probe":
        return {"capabilities": caps}
    if request["kind"] == "compare-render":
        return comparison_render(request, directory)

    root, level, recipe = request["assetRoot"], request["level"], request["recipe"]
    levels = ue.get_editor_subsystem(ue.LevelEditorSubsystem)
    if request["kind"] == "restore":
        require(caps["interchange"] and caps["materialFunctions"] and caps["sceneCapture"],
                "This editor is missing APIs required for UE restoration")
        require(not assets().does_directory_exist(root), f"Asset directory already exists: {root}")
        require(levels.new_level(level), f"Could not create {level}")
        world = ue.get_editor_subsystem(ue.UnrealEditorSubsystem).get_editor_world()
        ue.SystemLibrary.execute_console_command(world, "Interchange.FeatureFlags.Import.Enable 1")
        require(ue.SystemLibrary.get_console_variable_bool_value("Interchange.FeatureFlags.Import.Enable"),
                "Interchange import could not be enabled for the batch")
        caps["interchangeImportEnabled"] = True
        textures = {item["id"]: import_texture(request, directory, root, item) for item in recipe.get("textures", [])}
        materials = {spec["id"]: make_material(root, spec, textures) for spec in recipe["materials"]}
        meshes = {}
        for item in recipe["meshes"]:
            export_id = item["exportId"]
            if export_id not in meshes:
                meshes[export_id] = save(import_asset(request, directory, export_id, root + "/Meshes",
                                                     "SM_" + item["id"], ue.StaticMesh))
            actor = spawn(ue.StaticMeshActor, item["id"], item)
            component = actor.get_component_by_class(ue.StaticMeshComponent)
            require(component.set_static_mesh(meshes[export_id]), f"Could not assign mesh {item['id']}")
            for slot in range(component.get_num_materials()):
                component.set_material(slot, materials[item["material"]])
        add_lights(recipe)
        camera = spawn(ue.CameraActor, CAMERA_LABEL, recipe["camera"])
        set_prop(camera.get_component_by_class(ue.CameraComponent), "field_of_view", recipe["camera"].get("fov", 60))
        volume = spawn(ue.PostProcessVolume, "PIX Manual Exposure", {})
        set_prop(volume, "unbound", True)
        set_prop(volume, "settings", exposure(volume.get_editor_property("settings"), recipe.get("exposure", 0)))
        require(levels.save_current_level(), f"Could not save {level}")
    else:
        require(levels.load_level(level), f"Could not open {level}")
        found = [actor for actor in actors().get_all_level_actors()
                 if isinstance(actor, ue.CameraActor) and actor.get_actor_label() == CAMERA_LABEL]
        require(len(found) == 1, "Expected one saved PIX restoration camera")
        camera = found[0]

    return {"capabilities": caps, "level": level, "assets": sorted(assets().list_assets(root, recursive=True)),
            "renders": render(camera, recipe, directory)}


if __name__ == "__main__":
    request_path = Path(os.environ["PIX_UNREAL_REQUEST"])
    request = json.loads(request_path.read_text(encoding="utf-8"))
    try:
        receipt = {"status": "ok", **execute(request, request_path.parent)}
    except Exception:
        receipt = {"status": "editor-error", "diagnostic": traceback.format_exc()[-6000:]}
        ue.log_error(receipt["diagnostic"])
    receipt["nonce"] = request["nonce"]
    temporary = request_path.with_name("editor-receipt.tmp")
    temporary.write_text(json.dumps(receipt, ensure_ascii=False, allow_nan=False), encoding="utf-8")
    temporary.replace(request_path.with_name("editor-receipt.json"))
