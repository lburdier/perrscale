# PerrScale - cartes graphiques que Cycles sait utiliser sur ce PC, par type, dans le fichier donné après « -- ».
import bpy, json, sys

out = sys.argv[sys.argv.index('--') + 1]
found = {}
try:
    prefs = bpy.context.preferences.addons['cycles'].preferences
    for kind in ('OPTIX', 'CUDA', 'HIP', 'ONEAPI', 'METAL'):
        try:
            prefs.compute_device_type = kind
        except TypeError:
            continue
        try:
            prefs.refresh_devices()
        except AttributeError:
            prefs.get_devices()
        names = [d.name for d in prefs.devices if d.type == kind]
        if names:
            found[kind] = names
except KeyError:
    pass
with open(out, 'w', encoding='utf-8') as f:
    json.dump({'version': bpy.app.version_string, 'devices': found}, f)
