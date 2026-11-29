// Whether the tab around a component is on screen. Dockview's "onlyWhenVisible" renderer only detaches a hidden tab's
// element: its React tree stays mounted (N-W1). Heavy parts (result grids, charts and their workers) read this and
// unmount while the tab is hidden; what they show comes back from the result set when it is shown again.
import { createContext, useContext } from "react";

export const TabVisibleContext = createContext(true);

export const useTabVisible = () => useContext(TabVisibleContext);
