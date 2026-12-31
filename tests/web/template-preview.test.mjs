import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createRequire } from 'node:module';
import test from 'node:test';
import vm from 'node:vm';
const require=createRequire(import.meta.url);
const ExcelJS=require('../../src/MonoFlow.Web/wwwroot/vendor/exceljs.min.js');
const JSZip=require('../../src/MonoFlow.Web/wwwroot/vendor/jszip.min.js');
const source=readFileSync(new URL('../../src/MonoFlow.Web/wwwroot/template-preview.js',import.meta.url),'utf8');
class Element {
 constructor(tag){this.tag=tag;this.children=[];this.style={};this.dataset={};this.textContent='';}
 appendChild(child){this.children.push(child);return child;}
 set innerHTML(value){throw new Error('Untrusted HTML sink used: '+value);}
}
function helpers(){
 const window={};
 class Parser {parseFromString(xml){return {getElementsByTagName:()=>[],getElementsByTagNameNS:()=>Array.from(xml.matchAll(/<mergeCell\s+ref="([^"]+)"\s*\/?\s*>/g),m=>({getAttribute:()=>m[1]}))};}}
 vm.runInNewContext(source.replace('  window.monoTemplatePreview = {','  window.audit={SheetElement,validateXlsxRanges,Range,bounded};\n  window.monoTemplatePreview = {'),{window,document:{createElement:tag=>new Element(tag)},JSZip,DOMParser:Parser});
 return {...window.audit,SheetElement(sheet){
  const area=sheet.pageSetup.printArea?window.audit.Range(sheet.pageSetup.printArea):{top:1,left:1,bottom:Math.max(1,sheet.rowCount),right:Math.max(1,sheet.columnCount)};
  return window.audit.SheetElement(sheet,window.audit.bounded(area));
 }};
}
function all(node){return [node,...node.children.flatMap(all)];}
async function workbook(){const book=new ExcelJS.Workbook(),sheet=book.addWorksheet('Sample');sheet.getCell('A1').value='sample';return book;}
test('real ExcelJS roundtrip cannot turn style or cell text into HTML attributes',async()=>{
 const book=await workbook(),cell=book.worksheets[0].getCell('A1');
 cell.value='<img src=x onerror=alert(1)>';cell.font={color:{argb:'FF0000" data-audit-marker="injected'}};
 cell.alignment={horizontal:'left" onclick="injected',vertical:'top; background:url(https://invalid.test)'};
 const bytes=await book.xlsx.writeBuffer(),parsed=new ExcelJS.Workbook();await parsed.xlsx.load(bytes);
 const nodes=all(helpers().SheetElement(parsed.worksheets[0])),td=nodes.find(n=>n.tag==='td');
 assert.equal(td.textContent,cell.value);assert.equal(td.children.length,0);
 assert.doesNotMatch(td.style.cssText,/injected|url\(|onclick|data-audit-marker/i);
 assert.equal(nodes.filter(n=>n.tag==='img').length,0);
});
test('ordinary colours, alignment and clipped merges preserve a readable grid',async()=>{
 const book=await workbook(),sheet=book.worksheets[0];sheet.mergeCells('A1:B2');sheet.pageSetup.printArea='B2:C3';
 sheet.getCell('A1').font={color:{argb:'FF12ab34'},bold:true};sheet.getCell('A1').alignment={horizontal:'right',vertical:'middle'};
 const nodes=all(helpers().SheetElement(sheet)),cells=nodes.filter(n=>n.tag==='td');
 assert.equal(cells.length,4);assert.equal(cells[0].textContent,'sample');
 assert.match(cells[0].style.cssText,/color:#12AB34/);assert.match(cells[0].style.cssText,/text-align:right/);
});
test('preview refuses huge print ranges and merges without enumerating their cells',async()=>{
 const sheet=(await workbook()).worksheets[0];sheet.pageSetup.printArea='A1:XFD1048576';
 assert.throws(()=>helpers().SheetElement(sheet),/范围过大/);
 const zip=new JSZip();zip.file('xl/worksheets/sheet1.xml','<worksheet><mergeCells><mergeCell ref="A1:XFD1048576"/></mergeCells></worksheet>');
 const bytes=await zip.generateAsync({type:'nodebuffer'});
 await assert.rejects(()=>helpers().validateXlsxRanges(bytes),/范围过大/);
});
test('XML preflight accepts ordinary merges and rejects aggregate expansion before ExcelJS load',async()=>{
 const zip=new JSZip();zip.file('xl/worksheets/sheet1.xml','<worksheet><mergeCell ref="A1:B2"/></worksheet>');
 await helpers().validateXlsxRanges(await zip.generateAsync({type:'nodebuffer'}));
 zip.file('xl/worksheets/sheet1.xml','<worksheet>'+['A1:GR100','A101:GR200','A201:GR300'].map(ref=>`<mergeCell ref="${ref}"/>`).join('')+'</worksheet>');
 const bytes=await zip.generateAsync({type:'nodebuffer'});
 await assert.rejects(()=>helpers().validateXlsxRanges(bytes),/合并区域过大/);
});

test('template entry retains assistant scrolling and wireframe navigation',()=>{
 const window={},matched=[];
 const nodes=['other','field["quoted"]'].map(key=>({getAttribute:()=>key,scrollIntoView:()=>matched.push(key)}));
 vm.runInNewContext(source,{window,document:{querySelectorAll:()=>nodes}});
 const log={scrollTop:0,scrollHeight:120};window.monoAssistant.scroll(log);window.monoAssistant.scroll(null);
 assert.equal(log.scrollTop,120);
 window.monoWireframe.reveal('field["quoted"]');window.monoWireframe.reveal('missing');
 assert.deepEqual(matched,['field["quoted"]']);
});
