// 资料与单据共用的 Office 浏览器预览：近似还原模板并打印，不执行服务端 Office 转 PDF。
(function () {
  var loaded = {}, previews = new Set(), previewObserver;
  function track(container) {
    previews.add(container);
    if (!previewObserver && typeof MutationObserver !== 'undefined') {
      previewObserver = new MutationObserver(function () {
        Array.from(previews).forEach(function (item) { if (!item.isConnected) clear(item); });
      });
      previewObserver.observe(document.body, { childList: true, subtree: true });
    }
  }
  function load(src) {
    if (loaded[src]) return loaded[src];
    loaded[src] = new Promise(function (resolve, reject) {
      var script = document.createElement('script');
      script.src = src; script.async = true;
      script.onload = function () { resolve(); };
      script.onerror = function () { delete loaded[src]; reject(new Error('预览组件加载失败。')); };
      document.head.appendChild(script);
    });
    return loaded[src];
  }
  function clear(container) {
    if (!container) return;
    previews.delete(container);
    if (!previews.size && previewObserver) { previewObserver.disconnect(); previewObserver = null; }
    container.previewGeneration = (container.previewGeneration || 0) + 1;
    if (container.previewAbort) container.previewAbort.abort();
    container.previewAbort = null;
    reset(container);
  }
  function reset(container) {
    if (container.previewObserver) container.previewObserver.disconnect();
    container.previewObserver = null;
    if (container.previewObjectUrl) URL.revokeObjectURL(container.previewObjectUrl);
    container.previewObjectUrl = null;
    container.innerHTML = '';
    container.previewSurface = null;
  }
  async function surface(kind) {
    var host = document.createElement('div');
    host.style.width = 'max-content';
    var shadow = host.attachShadow({ mode: 'open' });
    var css = document.createElement('link');
    css.rel = 'stylesheet'; css.href = '/template-preview.css';
    var ready = new Promise(function (resolve, reject) { css.onload = resolve; css.onerror = function () { reject(new Error('预览样式加载失败。')); }; });
    shadow.appendChild(css);
    var content = document.createElement('div'); content.className = 'trial-' + kind;
    shadow.appendChild(content);
    return { host: host, content: content, ready: ready };
  }
  function notice(container, text, error) {
    var box = document.createElement('div');
    box.className = 'trial-notice' + (error ? ' error' : '');
    box.textContent = text;
    container.appendChild(box);
  }
  async function bytes(url, signal) {
    var target = new URL(url, document.baseURI);
    if (target.origin !== location.origin || target.pathname.indexOf('/files/') !== 0) throw new Error('预览文件地址无效。');
    var response = await fetch(target, { credentials: 'same-origin', cache: 'no-store', signal: signal });
    if (!response.ok || response.redirected || (response.headers.get('content-type') || '').includes('text/html')) throw new Error('文件无法读取或登录已失效。');
    if (Number(response.headers.get('content-length')) > 52428800) throw new Error('文件过大，请下载查看。');
    var data = await response.arrayBuffer();
    if (data.byteLength > 52428800) throw new Error('文件过大，请下载查看。');
    return data;
  }
  async function scaleToFit(container, content, generation) {
    container.appendChild(content);
    await new Promise(function (resolve) { requestAnimationFrame(function () { setTimeout(resolve, 40); }); });
    if (!active(container, generation)) return false;
    var holder = document.createElement('div');
    holder.className = 'trial-scale';
    holder.appendChild(content);
    container.appendChild(holder);
    function fit() {
      var width = content.scrollWidth || content.offsetWidth || 1;
      var height = content.scrollHeight || content.offsetHeight || 1;
      var scale = Math.min(1, Math.max(1, container.clientWidth - 28) / width);
      holder.style.width = Math.ceil(width * scale) + 'px';
      holder.style.height = Math.ceil(height * scale) + 'px';
      content.style.transformOrigin = 'top left'; content.style.transform = 'scale(' + scale + ')';
    }
    if (!active(container, generation)) return false;
    fit();
    container.previewObserver = new ResizeObserver(fit);
    container.previewObserver.observe(container); container.previewObserver.observe(content);
    container.previewSurface = content;
    return true;
  }
  function active(container, generation) { return container.isConnected && container.previewGeneration === generation; }
  async function renderDocx(container, data, generation) {
    reset(container);
    var view = await surface('docx'), content = view.content;
    container.appendChild(view.host); await view.ready;
    if (!active(container, generation)) return false;
    await docx.renderAsync(data, content, null, {
      className: 'docx', inWrapper: true, breakPages: true,
      renderHeaders: true, renderFooters: true, renderFootnotes: true, renderEndnotes: true,
      useBase64URL: true
    });
    // docx-preview places non-wrapping floating drawings in zero-size inline boxes.
    // Keep those boxes out of text alignment so centered headings do not move the image.
    content.querySelectorAll('p div').forEach(function (drawing) {
      if (drawing.style.width !== '0px' || drawing.style.height !== '0px' || !drawing.querySelector('img')) return;
      drawing.closest('p').style.position = 'relative'; drawing.style.position = 'absolute';
    });
    await Promise.all(Array.from(content.querySelectorAll('img')).map(function (img) { return img.decode ? img.decode().catch(function () {}) : Promise.resolve(); }));
    if (document.fonts) await document.fonts.ready;
    if (!active(container, generation)) return false;
    return await scaleToFit(container, view.host, generation);
  }
  async function renderXlsx(container, data, generation) {
    await load('/vendor/jszip.min.js');
    data = await validateXlsxRanges(data);
    var workbook = new ExcelJS.Workbook();
    await workbook.xlsx.load(data);
    var sheets = workbook.worksheets.filter(function (item) { return item.state !== 'hidden' && item.state !== 'veryHidden'; });
    if (!sheets.length) throw new Error('工作簿没有可预览的可见工作表。');
    if (sheets.length > 30) throw new Error('工作表过多，请下载查看。');
    if (!active(container, generation)) return false;
    reset(container);
    var view = await surface('xlsx'), content = view.content;
    container.appendChild(view.host); await view.ready;
    if (!active(container, generation)) return false;
    var count = 0;
    for (var sheet of sheets) {
      var areas = sheet.pageSetup.printArea ? sheet.pageSetup.printArea.split('&&').map(function (value) { return bounded(Range(value)); }) : [bounded({ top: 1, left: 1, bottom: Math.max(1, sheet.rowCount || 1), right: Math.max(1, sheet.columnCount || 1) })];
      for (var area of areas) {
        count += (area.bottom - area.top + 1) * (area.right - area.left + 1);
        if (count > 50000) throw new Error('工作簿预览区域过大，请下载查看。');
        var sheetView = SheetElement(sheet, area, sheets.length > 1);
        content.appendChild(sheetView);
        await sheetImages(workbook, sheet, sheetView, area);
      }
    }
    if (document.fonts) await document.fonts.ready;
    if (!active(container, generation)) return false;
    return await scaleToFit(container, view.host, generation);
  }
  async function render(container, format, url, data) {
    clear(container); track(container); var generation = container.previewGeneration;
    var abort = new AbortController(); container.previewAbort = abort;
    notice(container, '正在加载 ' + (format === 'docx' ? 'Word' : 'Excel') + ' 预览…');
    try {
      await load('/vendor/jszip.min.js');
      await load(format === 'docx' ? '/vendor/docx-preview.min.js' : '/vendor/exceljs.min.js');
      if (!active(container, generation)) return false;
      data = data || await bytes(url, abort.signal);
      if (!active(container, generation)) return false;
      return await (format === 'docx' ? renderDocx(container, data, generation) : renderXlsx(container, data, generation));
    } catch (error) {
      if (!active(container, generation) || abort.signal.aborted) return false;
      reset(container); notice(container, error && error.message ? error.message : '文件预览失败。', true);
      throw error;
    }
  }
  // Fetch only the requested preview page/segment. Original bytes are fetched only in full-layout mode.
  async function part(container, url, page) {
    clear(container); track(container); var generation = container.previewGeneration;
    var abort = new AbortController(); container.previewAbort = abort;
    try {
      var target = new URL(url, document.baseURI);
      if (target.origin !== location.origin || target.pathname.indexOf('/files/') !== 0) throw new Error('预览文件地址无效。');
      target.searchParams.set('previewPage', String(page));
      var response = await fetch(target, { credentials: 'same-origin', cache: 'no-store', signal: abort.signal });
      if (!response.ok || response.redirected) throw new Error('预览失败，可重新加载或下载原文件查看。');
      var type = response.headers.get('content-type') || '';
      if (type.startsWith('image/')) {
        var blob = await response.blob();
        if (!active(container, generation)) return null;
        var total = Number(response.headers.get('X-Total-Pages'));
        if (!Number.isInteger(total) || total < page || total > 100) throw new Error('预览页码无效。');
        var img = document.createElement('img'); img.className = 'paged-preview-image'; img.alt = String(page);
        container.previewObjectUrl = URL.createObjectURL(blob); img.src = container.previewObjectUrl;
        container.appendChild(img); if (img.decode) await img.decode();
        return active(container, generation) ? { total: total, kind: 'pdf' } : null;
      }
      if (!type.includes('application/json')) throw new Error('文件无法读取或登录已失效。');
      var value = await response.json();
      if (!active(container, generation)) return null;
      if (value.page !== page || !Number.isInteger(value.total) || value.total < page || value.total > 2000) throw new Error('预览页码无效。');
      var body = document.createElement(value.kind === 'markdown' ? 'div' : 'pre');
      body.className = value.kind === 'markdown' ? 'agent-answer' : 'paged-preview-text';
      // html is emitted only by the server's existing sanitized Markdown renderer.
      if (value.kind === 'markdown') body.innerHTML = value.html || ''; else body.textContent = value.text || '';
      container.appendChild(body);
      return { total: value.total, kind: value.kind };
    } catch (error) {
      if (!active(container, generation) || abort.signal.aborted) return null;
      reset(container); throw error;
    }
  }
  async function print(container) {
    var surface = container.previewSurface, generation = container.previewGeneration;
    if (!surface || !active(container, generation)) throw new Error('请等待预览加载完成。');
    var frame = document.createElement('iframe');
    frame.title = '打印文件'; frame.style.cssText = 'position:fixed;left:-10000px;top:0;width:1200px;height:900px;border:0';
    frame.setAttribute('sandbox', 'allow-same-origin allow-modals');
    document.body.appendChild(frame);
    try {
      var doc = frame.contentDocument;
      doc.open(); doc.write('<!doctype html><html><head><meta charset="utf-8"></head><body></body></html>'); doc.close();
      doc.title = document.title;
      var styles = Array.from(surface.shadowRoot.querySelectorAll('link[rel="stylesheet"],style'));
      var loading = styles.map(function (style) {
        var copy = style.cloneNode(true);
        var ready = copy.tagName === 'LINK' ? new Promise(function (resolve, reject) { copy.onload = resolve; copy.onerror = reject; }) : Promise.resolve();
        doc.head.appendChild(copy); return ready;
      });
      var content = surface.shadowRoot.querySelector('.trial-docx,.trial-xlsx').cloneNode(true);
      content.querySelectorAll('style').forEach(function (style) { doc.head.appendChild(style); });
      doc.body.appendChild(content);
      var css = doc.createElement('style');
      css.textContent = '@page{size:A4;margin:0}html,body{margin:0;padding:0;background:white;color:black;font:12pt Arial,"Microsoft YaHei",sans-serif}*{-webkit-print-color-adjust:exact;print-color-adjust:exact}.docx-wrapper{padding:0!important;background:white!important}.docx-wrapper>section.docx{box-shadow:none!important;margin:0!important;break-after:page}.docx-wrapper>section.docx:last-child{break-after:auto}.trial-xlsx{border:0;padding:0}.trial-xlsx-sheet{break-after:page;margin:0;padding:10mm;box-sizing:border-box}.trial-xlsx-sheet:last-child{break-after:auto}.trial-notice,.trial-xlsx-head,.trial-xlsx-grid thead,.trial-xlsx-grid .rownum,.trial-xlsx-grid col:first-child{display:none}.trial-xlsx-grid tr{break-inside:avoid}';
      var section = content.querySelector('section.docx');
      if (section && /^[\d.]+(px|pt|mm|cm|in)$/.test(section.style.width) && /^[\d.]+(px|pt|mm|cm|in)$/.test(section.style.minHeight)) css.textContent += '@page{size:' + section.style.width + ' ' + section.style.minHeight + '}';
      doc.head.appendChild(css);
      await Promise.all(loading);
      await Promise.all(Array.from(content.querySelectorAll('img')).map(function (img) { return img.decode ? img.decode().catch(function () {}) : Promise.resolve(); }));
      if (doc.fonts) await doc.fonts.ready;
      if (!active(container, generation)) return;
      content.querySelectorAll('.trial-xlsx-sheet').forEach(function (sheet) {
        var paper = sheet.dataset.paper === 'letter' ? [216,279] : [210,297];
        if (sheet.dataset.landscape === 'true') paper.reverse();
        var name = 'sheet' + Array.from(content.children).indexOf(sheet);
        var rule = doc.createElement('style');rule.textContent = '@page ' + name + '{size:' + paper[0] + 'mm ' + paper[1] + 'mm;margin:10mm}';doc.head.appendChild(rule);
        sheet.style.page = name;sheet.style.padding = '0';
        sheet.querySelectorAll('.trial-xlsx-paper img').forEach(function(img){img.style.left=(parseFloat(img.style.left)-26)+'px';img.style.top=(parseFloat(img.style.top)-17)+'px';});
        var scale = Math.min(1, ((paper[0] - 20) * 96 / 25.4) / Math.max(1,sheet.scrollWidth));
        sheet.style.zoom = scale;
      });
      frame.contentWindow.focus();frame.contentWindow.print();
    } finally { setTimeout(function () { frame.remove(); }, 60000); }
  }
  window.monoTemplatePreview = {
    clear: clear, print: print, part: part,
    docx: function (container, url) { return render(container, 'docx', url); },
    xlsx: function (container, url) { return render(container, 'xlsx', url); },
    docxBuffer: function (container, data) { return render(container, 'docx', null, data); },
    xlsxBuffer: function (container, data) { return render(container, 'xlsx', null, data); }
  };
  function Address(value) {
    var match = /^\$?([A-Z]{1,3})\$?([1-9][0-9]{0,6})$/.exec((value || '').toUpperCase());
    if (!match) return null;
    var column = 0;
    for (var i = 0; i < match[1].length; i++) column = column * 26 + match[1].charCodeAt(i) - 64;
    return { row: parseInt(match[2], 10), col: column };
  }
  function Letters(column) {
    var text = '';
    while (column > 0) { var remainder = (column - 1) % 26; text = String.fromCharCode(65 + remainder) + text; column = Math.floor((column - 1) / 26); }
    return text;
  }
  function Range(value) {
    if (!value) return null;
    var at = value.lastIndexOf('!');
    var text = (at >= 0 ? value.substring(at + 1) : value).replace(/\$/g, '').replace(/'/g, '');
    var parts = text.split(':');
    var first = Address(parts[0]), last = Address(parts[1] || parts[0]);
    if (!first || !last) return null;
    return { top: Math.min(first.row, last.row), left: Math.min(first.col, last.col), bottom: Math.max(first.row, last.row), right: Math.max(first.col, last.col) };
  }
  function Colour(value) {
    if (!value) return '';
    var argb = value.argb || value;
    if (typeof argb !== 'string' || !/^(?:[0-9a-f]{6}|[0-9a-f]{8})$/i.test(argb)) return '';
    return '#' + (argb.length === 8 ? argb.substring(2) : argb).toUpperCase();
  }
  function Border(side) {
    if (!side || !side.style) return '';
    var width = /medium|thick|double/.test(side.style) ? (side.style === 'thick' ? '3px' : '2px') : '1px';
    var style = /dash/.test(side.style) ? 'dashed' : /dot/.test(side.style) ? 'dotted' : side.style === 'double' ? 'double' : 'solid';
    return width + ' ' + style + ' ' + (Colour(side.color) || '#9ca3af');
  }
  function CellStyle(cell) {
    var style = [];
    var border = cell.border || {};
    var sides = { top: border.top, right: border.right, bottom: border.bottom, left: border.left };
    var explicit = Object.keys(sides).some(function (key) { return sides[key] && sides[key].style; });
    Object.keys(sides).forEach(function (key) {
      style.push('border-' + key + ':' + (explicit ? Border(sides[key]) || 'none' : '1px solid #e5e7eb'));
    });
    if (cell.font) {
      if (cell.font.bold) style.push('font-weight:600');
      if (cell.font.italic) style.push('font-style:italic');
      if (cell.font.name) style.push('font-family:' + JSON.stringify(String(cell.font.name).replace(/[;<>]/g,'')));
      var size = Number(cell.font.size); if (!Number.isFinite(size) || size <= 0 || size > 200) size = 11;
      style.push('font-size:' + Math.max(5, Math.round(size * 96 / 72)) + 'px');
      if (cell.font.color && Colour(cell.font.color)) style.push('color:' + Colour(cell.font.color));
    }
    if (cell.alignment) {
      if (cell.alignment.wrapText) style.push('white-space:pre-wrap;overflow-wrap:anywhere');
      var horizontal = cell.alignment.horizontal;
      if (['left', 'center', 'right', 'justify'].indexOf(horizontal) >= 0) style.push('text-align:' + horizontal);
      if (['top', 'middle', 'bottom'].indexOf(cell.alignment.vertical) >= 0) style.push('vertical-align:' + cell.alignment.vertical);
    }
    if (cell.fill && cell.fill.type === 'pattern' && cell.fill.pattern === 'solid') {
      var fill = Colour(cell.fill.fgColor);
      if (fill) style.push('background:' + fill);
    }
    return style.join(';');
  }
  function bounded(range) {
    if (!range || range.top < 1 || range.left < 1 || range.bottom > 1048576 || range.right > 16384 ||
      range.bottom - range.top + 1 > 2000 || range.right - range.left + 1 > 256 ||
      (range.bottom - range.top + 1) * (range.right - range.left + 1) > 50000)
      throw new Error('Excel 范围过大或无效，请缩小合并区域和打印区域。');
    return range;
  }
  // ExcelJS expands merged cells while loading. Check the XML before handing it the workbook.
  async function validateXlsxRanges(data) {
    var zip = await JSZip.loadAsync(data), mergedCells = 0, mergeCount = 0;
    var names = Object.keys(zip.files).filter(function (name) { return /^xl\/worksheets\/[^/]+\.xml$/.test(name); });
    for (var name of names) {
      var xml = new DOMParser().parseFromString(await zip.file(name).async('string'), 'application/xml');
      if (xml.getElementsByTagName('parsererror').length) throw new Error('Excel 结构无效。');
      for (var merge of Array.from(xml.getElementsByTagNameNS('*', 'mergeCell'))) {
        var range = bounded(Range(merge.getAttribute('ref')));
        mergedCells += (range.bottom - range.top + 1) * (range.right - range.left + 1);
        if (++mergeCount > 600 || mergedCells > 50000) throw new Error('Excel 合并区域过大，请缩小后重试。');
      }
    }
    // ExcelJS matches literal tag names; valid producers may use x:workbook/x:worksheet.
    // Normalize only SpreadsheetML element prefixes in this in-memory preview copy.
    var main = 'http://schemas.openxmlformats.org/spreadsheetml/2006/main', changed = false;
    for (var name of Object.keys(zip.files).filter(function (name) { return /^xl\/.*\.xml$/.test(name); })) {
      var text = await zip.file(name).async('string');
      if (!text.includes(main) || !/xmlns:[\w.-]+=/.test(text)) continue;
      var xml = new DOMParser().parseFromString(text, 'application/xml');
      if (xml.getElementsByTagName('parsererror').length) throw new Error('Excel 结构无效。');
      if (!Array.from(xml.getElementsByTagNameNS(main, '*')).some(function (node) { return node.prefix; })) continue;
      function copy(node) {
        if (node.nodeType !== 1) return node.cloneNode(true);
        var element = xml.createElementNS(node.namespaceURI, node.namespaceURI === main ? node.localName : node.nodeName);
        for (var attr of Array.from(node.attributes)) {
          if (attr.namespaceURI === 'http://www.w3.org/2000/xmlns/' && attr.value === main) continue;
          element.setAttributeNS(attr.namespaceURI, attr.name, attr.value);
        }
        for (var child of Array.from(node.childNodes)) element.appendChild(copy(child));
        return element;
      }
      var root = copy(xml.documentElement);
      if (root.namespaceURI === main) root.setAttributeNS('http://www.w3.org/2000/xmlns/', 'xmlns', main);
      xml.replaceChild(root, xml.documentElement);
      zip.file(name, new XMLSerializer().serializeToString(xml)); changed = true;
    }
    return changed ? await zip.generateAsync({ type: 'arraybuffer' }) : data;
  }
  function element(tag, text, className) {
    var node = document.createElement(tag);
    if (text != null) node.textContent = String(text);
    if (className) node.className = className;
    return node;
  }
  async function sheetImages(workbook, sheet, view, area) {
    var paper=view.querySelector('.trial-xlsx-paper');
    function x(col){var value=26;for(var i=area.left;i<=Math.floor(col);i++)value+=Math.max(24,Math.round((Number(sheet.getColumn(i).width)||8.43)*7+5));return value+(col-Math.floor(col))*Math.max(24,Math.round((Number(sheet.getColumn(Math.floor(col)+1).width)||8.43)*7+5));}
    function y(row){var value=17;for(var i=area.top;i<=Math.floor(row);i++)value+=(Number(sheet.getRow(i).height)||15)*96/72;return value+(row-Math.floor(row))*(Number(sheet.getRow(Math.floor(row)+1).height)||15)*96/72;}
    var pictures=sheet.getImages();if(pictures.length>100)throw new Error('工作表图片过多，请下载查看。');
    for(var picture of pictures){
      var range=picture.range, image=workbook.getImage(picture.imageId);if(!image||!range||!range.tl)continue;
      if(!['png','jpeg','jpg','gif'].includes(image.extension)){notice(view,'此工作表含浏览器无法预览的图片，请下载核对。');continue;}
      var col=range.tl.col,row=range.tl.row;if(col<area.left-1||row<area.top-1||col>=area.right||row>=area.bottom)continue;
      var img=element('img');img.alt='工作表图片';
      var blob=image.base64 ? null : new Blob([image.buffer],{type:'image/'+(image.extension==='jpg'?'jpeg':image.extension)});
      var url=blob?URL.createObjectURL(blob):image.base64;
      try{
        img.src=url;img.style.position='absolute';img.style.left=x(col)+'px';img.style.top=y(row)+'px';
        var width=range.ext?range.ext.width:range.br?x(range.br.col)-x(col):null;
        var height=range.ext?range.ext.height:range.br?y(range.br.row)-y(row):null;
        if(width>0)img.style.width=width+'px';if(height>0)img.style.height=height+'px';paper.appendChild(img);
        await img.decode().catch(function(){});
        if(blob)img.src=await new Promise(function(resolve,reject){var reader=new FileReader();reader.onload=function(){resolve(reader.result);};reader.onerror=reject;reader.readAsDataURL(blob);});
      }finally{if(blob)URL.revokeObjectURL(url);}
    }
  }
  function CellText(cell) {
    var value=cell.value;if(value && typeof value==='object' && ('result' in value))value=value.result;
    if(value instanceof Date){return value.getUTCFullYear()+'-'+String(value.getUTCMonth()+1).padStart(2,'0')+'-'+String(value.getUTCDate()).padStart(2,'0');}
    if(typeof value==='number' && cell.numFmt && cell.numFmt!=='General'){
      var fmt=cell.numFmt.split(';')[0], fraction=/[0#]\.([0#]+)/.exec(fmt), percent=fmt.includes('%');
      var decimals=fraction?Math.min(12,fraction[1].length):0, minimum=fraction?Math.min(12,(fraction[1].match(/0/g)||[]).length):0;
      if(/[0#]/.test(fmt) && !/[ymdh]/i.test(fmt))return (/[¥￥$]/.exec(fmt)||[''])[0]+(percent?value*100:value).toLocaleString('en-US',{useGrouping:fmt.includes(','),minimumFractionDigits:minimum,maximumFractionDigits:decimals})+(percent?'%':'');
    }
    return cell.text == null ? '' : cell.text;
  }
  function HeaderFooterText(value) {
    return String(value).replace(/&K[0-9a-f]{6}/ig,'').replace(/&"[^"]*"/g,'').replace(/&[0-9]+/g,'').replace(/&[LCR]/g,' ').replace(/&[BIUESXY]/g,'').replace(/&&/g,'&');
  }
  function SheetElement(sheet, area, showSheetName) {
    var merges = (sheet.model && sheet.model.merges) || [], total = 0;
    if (merges.length > 600) throw new Error('Excel 合并区域过多。');
    merges = merges.map(function (value) {
      var range = bounded(Range(value)); total += (range.bottom - range.top + 1) * (range.right - range.left + 1);
      if (total > 50000) throw new Error('Excel 合并区域过大。');
      return range;
    }).filter(function (range) { return range.bottom >= area.top && range.top <= area.bottom && range.right >= area.left && range.left <= area.right; });
    var view = element('div', null, 'trial-xlsx-sheet'), heading = element('div', null, 'trial-xlsx-head');
    view.dataset.landscape = sheet.pageSetup.orientation === 'landscape';view.dataset.paper = sheet.pageSetup.paperSize === 1 ? 'letter' : 'a4';
    // Sheet names identify tabs in multi-sheet files; they are not document titles.
    if (showSheetName) heading.appendChild(element('strong', sheet.name));
    heading.appendChild(element('span', '打印区域 ' + Letters(area.left) + area.top + ':' + Letters(area.right) + area.bottom));
    view.appendChild(heading);
    var header = sheet.headerFooter && sheet.headerFooter.oddHeader;
    if (header) view.appendChild(element('div', HeaderFooterText(header), 'trial-xlsx-pagehead'));
    var table = element('table', null, 'trial-xlsx-grid'), cols = element('colgroup'), first = element('col'), natural = 26;
    first.style.width = '26px'; cols.appendChild(first);
    for (var column = area.left; column <= area.right; column++) {
      var width = Number(sheet.getColumn(column).width);
      if (!Number.isFinite(width) || width <= 0 || width > 255) width = 8.43;
      width = Math.max(24, Math.round(width * 7 + 5)); natural += width;
      var col = element('col'); col.style.width = width + 'px'; cols.appendChild(col);
    }
    table.style.width = natural + 'px'; table.appendChild(cols);
    var head = element('thead'), labels = element('tr'); labels.appendChild(element('th', '', 'corner'));
    for (var index = area.left; index <= area.right; index++) labels.appendChild(element('th', Letters(index)));
    head.appendChild(labels); table.appendChild(head);
    var body = element('tbody');
    for (var row = area.top; row <= area.bottom; row++) {
      var tr = element('tr'), height = Number(sheet.getRow(row).height);
      if (!Number.isFinite(height) || height <= 0 || height > 409) height = 15;
      tr.style.height = Math.max(10, Math.round(height * 96 / 72)) + 'px'; tr.appendChild(element('th', row, 'rownum'));
      for (var column = area.left; column <= area.right; column++) {
        var merge = merges.find(function (range) { return row >= range.top && row <= range.bottom && column >= range.left && column <= range.right; });
        if (merge && (row !== Math.max(area.top, merge.top) || column !== Math.max(area.left, merge.left))) continue;
        var cell = sheet.getCell(merge ? merge.top : row, merge ? merge.left : column);
        var td = element('td', CellText(cell));
        td.rowSpan = merge ? Math.min(merge.bottom, area.bottom) - row + 1 : 1;
        td.colSpan = merge ? Math.min(merge.right, area.right) - column + 1 : 1;
        td.style.cssText = CellStyle(cell); tr.appendChild(td); column += td.colSpan - 1;
      }
      body.appendChild(tr);
    }
    table.appendChild(body); var paper=element('div',null,'trial-xlsx-paper');paper.appendChild(table);view.appendChild(paper);
    var footer=sheet.headerFooter && sheet.headerFooter.oddFooter;
    if(footer)view.appendChild(element('div',HeaderFooterText(footer),'trial-xlsx-pagehead'));
    return view;
  }
})();

// Template assistant and wireframe navigation share this feature entry.
window.monoAssistant = {
  scroll: function (element) {
    if (element) element.scrollTop = element.scrollHeight;
  }
};
window.monoWireframe = {
  reveal: function (key) {
    var target = null;
    var nodes = document.querySelectorAll('[data-wire-key]');
    for (var i = 0; i < nodes.length; i++) {
      if (nodes[i].getAttribute('data-wire-key') === key) { target = nodes[i]; break; }
    }
    if (target) target.scrollIntoView({ block: 'nearest', behavior: 'smooth' });
  }
};
