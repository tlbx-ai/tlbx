/** Set only by the mobile shells in the embedded workspace document. */
export function isNativeWorkspace(): boolean {
  if (typeof document === 'undefined') return false;
  const { tlbxIos, tlbxAndroid } = document.documentElement.dataset;
  return tlbxIos === '1' || tlbxAndroid === '1';
}
