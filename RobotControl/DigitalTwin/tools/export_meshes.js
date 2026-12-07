// Dump every STEP mesh as raw JSON (mm, assembly coordinates) for the Python analysis. Read-only on the STEP file.
const fs=require('fs');const occt=require('occt-import-js')();
occt.then(o=>{
 const r=o.ReadStepFile(fs.readFileSync(process.argv[2]),{linearUnit:'millimeter',linearDeflection:parseFloat(process.argv[4]||'0.2'),angularDeflection:0.3});
 const out=r.meshes.map((m,i)=>({i,name:m.name,pos:Array.from(m.attributes.position.array),nrm:m.attributes.normal?Array.from(m.attributes.normal.array):null,idx:Array.from(m.index.array),faces:(m.brep_faces||[]).map(f=>[f.first,f.last,f.color||null]),color:m.color||null}));
 fs.writeFileSync(process.argv[3],JSON.stringify(out));console.log('ok',out.length);
});
