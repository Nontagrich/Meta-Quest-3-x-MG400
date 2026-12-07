const fs=require('fs');const occt=require('occt-import-js')();
occt.then(o=>{
 const buf=fs.readFileSync(process.argv[2]);
 const r=o.ReadStepFile(buf,{linearUnit:'millimeter',linearDeflection:0.2,angularDeflection:0.3});
 console.log('success',r.success,'meshes',r.meshes.length);
 function walk(n,d){console.log(' '.repeat(d)+n.name+' meshes:'+JSON.stringify(n.meshes));(n.children||[]).forEach(c=>walk(c,d+1));}
 walk(r.root,0);
 r.meshes.forEach((m,i)=>{const p=m.attributes.position.array;let mn=[1e9,1e9,1e9],mx=[-1e9,-1e9,-1e9];for(let k=0;k<p.length;k+=3)for(let a=0;a<3;a++){mn[a]=Math.min(mn[a],p[k+a]);mx[a]=Math.max(mx[a],p[k+a]);}
  console.log(i,m.name,'tri',m.index.array.length/3,'col',JSON.stringify(m.color),'bb',mn.map(v=>v.toFixed(0)),mx.map(v=>v.toFixed(0)));});
});
