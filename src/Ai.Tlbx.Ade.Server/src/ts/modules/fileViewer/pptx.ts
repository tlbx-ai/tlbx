import { PptxViewer } from '@meshesha/pptxjs';
import { officeFrame } from './officeFrame';
officeFrame(async (bytes, content, bar) => {
  const viewer = new PptxViewer(content, { mode: 'list', scale: 'fit' });
  await viewer.load(bytes);
  const picker = document.createElement('select');
  for (let i = 1; i <= viewer.slideCount; i++)
    picker.add(new Option(String(i) + ' / ' + String(viewer.slideCount)));
  picker.onchange = () =>
    viewer.getSlideElement(picker.selectedIndex)?.scrollIntoView({ block: 'start' });
  bar.append(picker);
});
