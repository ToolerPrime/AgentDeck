"""Trusted Blender-side implementation. No model-generated Python is executed."""
import bpy, json, math, os, sys
from pathlib import Path
from mathutils import Vector, Matrix

def bounds(o):
    p = [o.matrix_world @ Vector(v) for v in o.bound_box]
    return [[min(v[i] for v in p), max(v[i] for v in p)] for i in range(3)]

def span(b, a): return b[a][1]-b[a][0]

def measure():
    s = bpy.context.scene
    b = {o.name: bounds(o) for o in s.objects if o.type == 'MESH'}
    if not all(math.isfinite(v) for box in b.values() for pair in box for v in pair): raise ValueError('non-finite mesh bounds')
    g, bump = b['grille_shell'], b['bumper']
    return {'metrics': {'grille_width_ratio': span(g,1)/span(bump,1), 'grille_height_ratio': span(g,2)/span(bump,1)},
            'bounds': b, 'vertices': {o.name:len(o.data.vertices) for o in s.objects if o.type=='MESH'}}

def run(job):
    src = Path(job['source']).resolve(); out = Path(job['output']).resolve()
    if not src.is_file() or src == out or not out.parent.is_dir() or out.exists(): raise ValueError('unsafe output')
    if job.get('mcp'):
        # Require an explicitly opened isolated run file; never touch another open project.
        current = Path(bpy.data.filepath).resolve()
        if current != Path(job['expected_open']).resolve(): raise ValueError('MCP scene mismatch: open the isolated baseline first')
        if current != src: bpy.ops.wm.open_mainfile(filepath=str(src), load_ui=False, use_scripts=False)
    elif Path(bpy.data.filepath).resolve() != src: raise ValueError('incorrect source loaded')
    before = measure(); edit = job.get('edit')
    if edit:
        if set(edit) != {'group','width_scale','height_scale'} or edit['group']!='grille': raise ValueError('unsupported edit')
        a, z = edit['width_scale'],edit['height_scale']
        if not all(type(v) in (int,float) and math.isfinite(v) and .97 <= v <= 1.03 for v in (a,z)): raise ValueError('out-of-bounds edit')
        # All grille trim, mesh, ornament and shell move together, anchored at the shell center.
        g = before['bounds']['grille_shell']; center = Vector([(x+y)/2 for x,y in g]); center.y=0
        xf = Matrix.Translation(center) @ Matrix.Diagonal((1,a,z,1)) @ Matrix.Translation(-center)
        for o in bpy.context.scene.objects:
            if o.type=='MESH' and o.name.startswith('grille_'): o.matrix_world = xf @ o.matrix_world
        bpy.context.view_layer.update()
    report=measure(); s=bpy.context.scene
    # Save before adjusting lights/camera/render settings; preserve the production scene.
    bpy.ops.wm.save_as_mainfile(filepath=str(out),copy=False)
    if job.get('render',True):
        trailer=bpy.data.collections['Trailer']
        saved=(s.render.engine,s.cycles.device,s.cycles.samples,s.cycles.use_denoising,s.render.resolution_x,s.render.resolution_y,s.render.resolution_percentage,trailer.hide_render,s.camera,s.render.image_settings.file_format,s.render.filepath)
        ortho=bpy.data.objects['cam_ortho_solo']; camera_loc=ortho.location.copy(); camera_scale=ortho.data.ortho_scale
        try:
            s.render.engine='CYCLES'; s.cycles.device='CPU'; s.cycles.samples=4; s.cycles.use_denoising=True
            s.render.resolution_x=680; s.render.resolution_y=480; s.render.resolution_percentage=100; trailer.hide_render=True
            for name in ('cam_front','cam_ortho_solo'):
                if name=='cam_ortho_solo':
                    ortho.location.x=4.6; ortho.data.ortho_scale=10.8; s.render.resolution_x=900
                s.camera=bpy.data.objects[name]; s.render.image_settings.file_format='PNG'
                s.render.filepath=str(out.parent/(out.stem+'-'+name+'.png')); bpy.ops.render.render(write_still=True)
        finally:
            ortho.location=camera_loc; ortho.data.ortho_scale=camera_scale
            (s.render.engine,s.cycles.device,s.cycles.samples,s.cycles.use_denoising,s.render.resolution_x,s.render.resolution_y,s.render.resolution_percentage,trailer.hide_render,s.camera,s.render.image_settings.file_format,s.render.filepath)=saved
    Path(job['report']).write_text(json.dumps(report),encoding='utf-8')

if __name__=='__main__':
    run(json.loads(Path(sys.argv[sys.argv.index('--')+1]).read_text(encoding='utf-8-sig')))
