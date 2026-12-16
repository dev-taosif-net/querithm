// A snapshot object sent by name (completion Phase 2 slice 7, SchemaSnapshot.namesOnly): what it says of its details.
import type { SnapObject } from "./contract";

/**
 * The object's columns, parameters, indexes, members and comment are not here yet: its schema is so large that it came by
 * name (`detailCount`), and nothing read them so far (store/objectDetails.ts). An object without them is not "no columns".
 */
export const detailsPending = (o: SnapObject): boolean => o.detailCount != null && o.columns == null;

/** How many columns a table or view has (a routine: parameters, when its details are not read), known without its details. */
export const columnCount = (o: SnapObject): number => o.columns?.length ?? o.detailCount ?? 0;
