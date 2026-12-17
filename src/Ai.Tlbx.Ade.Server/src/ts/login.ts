import { initLoginPage } from './modules/login';
import { initThemeFromBrowserCache } from './modules/theming/themes';
import { clearPendingAppRefreshMarker } from './modules/updating/appShellState';

initThemeFromBrowserCache();
clearPendingAppRefreshMarker();
void initLoginPage();
