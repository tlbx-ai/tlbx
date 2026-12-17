import { renderAsync } from 'docx-preview';
import { officeFrame } from './officeFrame';
officeFrame(async (bytes, content) => {
  await renderAsync(bytes, content, undefined, { renderAltChunks: false, useBase64URL: true });
});
