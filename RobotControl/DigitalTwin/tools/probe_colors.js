const fs=require('fs');const occt=require('occt-import-js')();
occt.then(o=>{
 const r=o.ReadStepFile(fs.readFileSync(process.argv[2]),{linearUnit:'millimeter',linearDeflection:1.0,angularDeflection:0.5});
 let withFaceColor=0,faces=0;const cols=new Map();
 r.meshes.forEach(m=>{(m.brep_faces||[]).forEach(f=>{faces++;if(f.color){withFaceColor++;const k=f.color.map(v=>v.toFixed(2)).join(',');cols.set(k,(cols.get(k)||0)+1);}})});
 console.log('faces',faces,'with color',withFaceColor,'distinct',cols.size);console.log([...cols.entries()].sort((a,b)=>b[1]-a[1]).slice(0,15));
 const m=r.meshes[154];console.log(Object.keys(m), m.brep_faces&&m.brep_faces.length, m.brep_faces&&JSON.stringify(m.brep_faces[0]));
 const n=r.meshes.filter(x=>x.color).map(x=>x.color.map(v=>v.toFixed(2)).join(','));console.log(new Set(n));
});
