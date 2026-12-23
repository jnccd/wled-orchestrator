import { components } from "../generated/api";
import axios from "axios";

export type LedSegmentGroups = components["schemas"]["DataStoreRoot"];
export type LedSegmentGroup = components["schemas"]["LedSegmentGroup"];
export type LedSegment = components["schemas"]["LedSegment"];
export type LedTheme = components["schemas"]["LedTheme"];
export type LedThemeModifier = components["schemas"]["LedThemeModifier"];

export type LedThemeTypes = components["schemas"]["LedThemeTypes"];
export type LedThemeTypeInfo = components["schemas"]["TypeInfo"];
export type LedThemeTypePropertyInfo =
  components["schemas"]["TypePropertyInfo"];
export type GenerateFrontendFormData =
  components["schemas"]["GenerateFrontendFormData"];
export type CompoundTypeInfo = components["schemas"]["CompoundTypeInfo"];

export const baseUrl = import.meta.env.VITE_DEV_BACKEND_ADDRESS
  ? import.meta.env.VITE_DEV_BACKEND_ADDRESS
  : window.location.href;
console.log(`baseUrl ${baseUrl}`);
export const apiClient = axios.create({
  baseURL: baseUrl,
  withCredentials: false,
});

export const wledOrchStateQueryKey = "wledOrchState";
export const getWledOrchState = () =>
  apiClient.get<LedSegmentGroups>(`/state`).then((res) => res.data);

export const moveSegment = (args: {
  segmentId: string;
  targetGroupId: string | null;
}) =>
  apiClient
    .put(`/state/segments/${args.segmentId}/move`, null, {
      params: {
        targetGroupId: args.targetGroupId,
      },
    })
    .then((res) => res.data);

export const renameSegment = (args: { segmentId: string; newName: string }) =>
  apiClient
    .put(`/state/segments/${args.segmentId}/name`, null, {
      params: {
        newName: args.newName,
      },
    })
    .then((res) => res.data);

export const setSegmentGammaExponentOverride = (args: {
  segmentId: string;
  gammaExponentOverride: number;
}) =>
  apiClient
    .put(`/state/segments/${args.segmentId}/gamma`, null, {
      params: {
        gammaExponentOverride: args.gammaExponentOverride,
      },
    })
    .then((res) => res.data);

export const renameGroup = (args: { groupId: string; newName: string }) =>
  apiClient
    .put(`/state/groups/${args.groupId}/name`, null, {
      params: {
        newName: args.newName,
      },
    })
    .then((res) => res.data);

// Switches what drives the group. "Screen" hands its segments to the capture server: the updater stops
// painting them, stops clearing them and never releases realtime on their device.
export const putGroupSource = (args: {
  groupId: string;
  source: "Theme" | "Screen";
}) =>
  apiClient
    .put(`/state/groups/${args.groupId}/source`, JSON.stringify(args.source), {
      headers: { "Content-Type": "application/json" },
    })
    .then((res) => res.data);

// Per group, like the theme parameters: this group's capture server. The orchestrator derives the LED
// range from the group's segments and pushes it, so the address is the only thing configured here.
export const putGroupCaptureServerUrl = (args: {
  groupId: string;
  url: string | null;
}) =>
  apiClient
    .put(
      `/state/groups/${args.groupId}/captureserver`,
      JSON.stringify(args.url ?? ""),
      { headers: { "Content-Type": "application/json" } }
    )
    .then((res) => res.data);

export const deleteGroup = (args: { groupId: string }) =>
  apiClient.delete(`/state/groups/${args.groupId}`).then((res) => res.data);

// Copies the groups settings (theme, theme stash, source, capture server) into a new group; the
// segments are physical and stay with the original. Resolves to the new group's id.
export const duplicateGroup = (args: { groupId: string }) =>
  apiClient
    .post<unknown, { data: string }>(
      `/state/groups/${args.groupId}/duplicate`
    )
    .then((res) => res.data);

// eslint-disable-next-line @typescript-eslint/no-explicit-any
export const setGroupTheme = (args: { groupId: string; newTheme: any }) => {
  // Clearing the theme sends an explicit JSON null body (the server accepts null to remove the theme).
  const clearsTheme = args.newTheme === null;
  return apiClient
    .put(
      `/state/groups/${args.groupId}/theme`,
      clearsTheme ? JSON.stringify(null) : args.newTheme,
      clearsTheme
        ? { headers: { "Content-Type": "application/json" } }
        : undefined
    )
    .then((res) => res.data);
};

// eslint-disable-next-line @typescript-eslint/no-explicit-any
export const addThemeModifier = (args: { groupId: string; newModifier: any; index: number | null }) =>
  apiClient
    .post(`/state/groups/${args.groupId}/theme/modifiers`, args.newModifier, {
      params: {
        index: args.index,
      },
    })
    .then((res) => res.data);

export const deleteThemeModifier = (args: {
  groupId: string;
  modifierId: string;
}) =>
  apiClient
    .delete(`/state/groups/${args.groupId}/theme/modifiers/${args.modifierId}`)
    .then((res) => res.data);

export const setThemeModifier = (args: {
  groupId: string;
  modifierId: string;
  newModifier: LedThemeModifier;
}) => {
  console.log("new modifier", args.newModifier);
  return apiClient
    .put(
      `/state/groups/${args.groupId}/theme/modifiers/${args.modifierId}`,
      args.newModifier
    )
    .then((res) => res.data);
};

export const setActivated = (args: { newActivated: boolean }) =>
  apiClient
    .put(`/state/activated`, null, {
      params: {
        newActivated: args.newActivated,
      },
    })
    .then((res) => res.data);

export const getThemeTypes = () =>
  apiClient.get<LedThemeTypes>(`/theme-types`).then((res) => res.data);
