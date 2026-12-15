// Public API of the tier-1 autocomplete engine (§9).
export type {
  Clause, CompletionRequest, CompletionResult, CursorContext, SchemaIndex, TableInScope, Tier1Item,
} from "./types";
export { tokenize, scan, semanticSpans, SEMANTIC_MAX_STATEMENTS } from "./scanner";
export type { SemanticKind, SemanticSpan, Token, TokenKind } from "./scanner";
export { buildSchemaIndex, findObject, resolveTable } from "./schemaIndex";
export { complete } from "./complete";
export { matchRank, humpMatch, sortText } from "./rank";
export {
  statementBoundsAt, detectUse, useBefore, undeclaredParameters, unsetUserVariables, identifierAt, wordSpanAt, columnsInsertion, resolveObjectAt,
} from "./sqlText";
export type { IdentifierAt, ResolvedAt } from "./sqlText";
export { keywordCaseEdit, applyKeywordCase } from "./keywordCase";
export type { CaseEdit } from "./keywordCase";
export { firstStatementLine, statementTitle } from "./statementTitle";
