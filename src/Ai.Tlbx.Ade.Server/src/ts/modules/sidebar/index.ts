/**
 * Sidebar Module
 *
 * Re-exports sidebar functionality including session list
 * rendering and sidebar collapse/expand behavior.
 */

export * from './spacesTreeSidebar';
export * from './collapse';
export * from './shareAccess';
export * from './networkSection';
export * from './voiceSection';
export * from './backgroundSessionsSection';
export * from './sidebarUpdater';
export * from './sessionDrag';
export { syncSidebarNavButtons } from './sidebarNav';
export { initTrafficIndicator } from './trafficIndicator';
export { initHeatIndicator } from './heatIndicator';
