import { dialogCatalog as coreCatalog, renderDialog as coreRender, bindDialog as coreBind } from './dialogs.js';
import { dialogExtras } from './dialog-extras.js';
import { extensionDialogCatalog, renderExtensionDialog, bindExtensionDialog } from './extension-windows.js';
export const dialogCatalog = [...coreCatalog, ...extensionDialogCatalog];
export function renderDialog(id) {
  return extensionDialogCatalog.some(item=>item.id===id)?renderExtensionDialog(id):coreRender(id);
}
export const bindDialog = dialogExtras((root,id) =>
  extensionDialogCatalog.some(item=>item.id===id)?bindExtensionDialog(root,id):coreBind(root,id));
