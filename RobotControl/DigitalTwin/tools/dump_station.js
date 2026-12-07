const fs=require('fs');const occt=require('occt-import-js')();
occt.then(o=>{
 const t=Date.now();
 const r=o.ReadStepFile(fs.readFileSync(process.argv[2]),{linearUnit:'millimeter',linearDeflection:0.5,angularDeflection:0.4});
 console.error('read ms',Date.now()-t,'ok',r.success,'meshes',r.meshes.length);
 const out=r.meshes.map((m,i)=>{const p=m.attributes.position.array;let mn=[1e9,1e9,1e9],mx=[-1e9,-1e9,-1e9];for(let k=0;k<p.length;k+=3)for(let a=0;a<3;a++){mn[a]=Math.min(mn[a],p[k+a]);mx[a]=Math.max(mx[a],p[k+a]);}
  return {i,name:m.name,tri:m.index.array.length/3,color:m.color||null,faces:(m.brep_faces||[]).length,mn:mn.map(Math.round),mx:mx.map(Math.round)}});
 fs.writeFileSync(process.argv[3],JSON.stringify(out));
 function walk(n,d,acc){acc.push(' '.repeat(d)+n.name+(n.meshes.length?' ['+n.meshes+']':''));(n.children||[]).forEach(c=>walk(c,d+1,acc));return acc;}
 fs.writeFileSync(process.argv[3]+'.tree.txt',walk(r.root,0,[]).join('\n'));
});
