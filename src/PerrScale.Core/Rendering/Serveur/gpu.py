# PerrScale - réglages d'une instance de Blender du serveur de rendu.
# Arguments après « -- » : type de carte (OPTIX, CUDA, HIP, ONEAPI, METAL ou NONE), numéro de la carte (-1 : toutes),
# « anim » ou « still », dossier des images, fichier où noter la plage d'images de la scène.
import bpy, json, sys

kind, index, mode, output, info = sys.argv[sys.argv.index('--') + 1:][:5]
index = int(index)
scene = bpy.context.scene
render = scene.render

if index <= 0:
    with open(info, 'w', encoding='utf-8') as f:
        json.dump({'start': scene.frame_start, 'end': scene.frame_end, 'step': scene.frame_step, 'current': scene.frame_current, 'engine': render.engine}, f)

if render.engine == 'CYCLES':
    gpus = []
    if kind != 'NONE':
        prefs = bpy.context.preferences.addons['cycles'].preferences
        prefs.compute_device_type = kind
        try:
            prefs.refresh_devices()
        except AttributeError:
            prefs.get_devices()
        gpus = [d for d in prefs.devices if d.type == kind]
        for d in prefs.devices:
            d.use = False
        for i, d in enumerate(gpus):
            d.use = index < 0 or i == index % len(gpus)
    scene.cycles.device = 'GPU' if gpus else 'CPU'

if mode == 'still':
    # Une image seule ne remplace pas les « # » : on lui donne son nom complet, comme pour une animation.
    render.filepath = output + '/image_####'
    render.filepath = render.frame_path(frame=scene.frame_current)
    bpy.ops.render.render(write_still=True)
else:
    # Chaque instance réserve l'image qu'elle calcule par un fichier vide, et saute celles des autres.
    render.use_placeholder = True
    render.use_overwrite = False
