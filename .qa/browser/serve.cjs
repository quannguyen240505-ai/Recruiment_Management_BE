const http=require('node:http'), fs=require('node:fs'), path=require('node:path');
const root=path.resolve(process.argv[2]);
const types={'.html':'text/html; charset=utf-8','.js':'application/javascript','.css':'text/css','.png':'image/png','.svg':'image/svg+xml','.ico':'image/x-icon','.woff2':'font/woff2','.json':'application/json'};
http.createServer((req,res)=>{
 let target=path.resolve(root,'.'+decodeURIComponent(new URL(req.url,'http://localhost').pathname));
 if(target!==root&&!target.startsWith(root+path.sep)){res.writeHead(400);return res.end();}
 try{if(!fs.statSync(target).isFile())target=path.join(root,'index.html');}catch{target=path.join(root,'index.html');}
 res.setHeader('Content-Type',types[path.extname(target)]||'application/octet-stream');
 fs.createReadStream(target).on('error',()=>{res.writeHead(404);res.end()}).pipe(res);
}).listen(4200,'127.0.0.1',()=>console.log('FE listening on http://localhost:4200'));