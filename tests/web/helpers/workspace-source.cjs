// Exercise the same scripts in the same order as the application, without a second asset list.
const fs = require('node:fs');
const path = require('node:path');
module.exports = function workspaceSource() {
 const root = path.resolve(__dirname, '../../..');
 const app = fs.readFileSync(path.join(root, 'src/MonoFlow.Web/Components/App.razor'), 'utf8');
 const scripts = [...app.matchAll(/<script src="@Asset\("(workspace(?:-interactions)?\.js)"\)"/g)].map(match => match[1]);
 if (!scripts.length) throw new Error('Workspace scripts missing from App.razor');
 return scripts.map(file => fs.readFileSync(path.join(root, 'src/MonoFlow.Web/wwwroot', file), 'utf8')).join('');
};
