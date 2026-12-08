import { useState } from "react";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  getThemeTypes,
  getWledOrchState,
  putGroupCaptureServerUrl,
  putGroupSource,
  setGroupTheme,
  wledOrchStateQueryKey,
} from "../../hooks/useWledOrchApi";
import {
  Button,
  Text,
  HStack,
  VStack,
  Input,
  Menu,
  MenuButton,
  MenuItem,
  MenuList,
} from "@chakra-ui/react";
import { ChevronDownIcon } from "@chakra-ui/icons";
import { useSelectedGroupStore } from "../../hooks/useLocalStore";
import { readProperty } from "../../utils/untypedPropertyAccess";

// Kept as its own component and mounted with the group id as key, so switching groups gives it fresh
// local state instead of keeping the previous group's draft in the box.
const CaptureServerField = ({
  groupId,
  savedUrl,
}: {
  groupId: string;
  savedUrl: string | null | undefined;
}) => {
  const queryClient = useQueryClient();
  const [url, setUrl] = useState(savedUrl ?? "");
  const mutation = useMutation({
    mutationFn: putGroupCaptureServerUrl,
    onSuccess: () =>
      queryClient.invalidateQueries({ queryKey: [wledOrchStateQueryKey] }),
  });

  const saved = savedUrl ?? "";
  const dirty = url.trim() !== saved;
  const apply = () => mutation.mutate({ groupId, url: url.trim() || null });

  return (
    <HStack spacing={2}>
      <Text fontSize={"0.9rem"} opacity={0.8}>
        Capture server:
      </Text>
      <Input
        size="sm"
        width={"16rem"}
        placeholder="http://127.0.0.1:7800"
        value={url}
        onChange={(e) => setUrl(e.target.value)}
        onKeyDown={(e) => {
          if (e.key === "Enter" && dirty) apply();
        }}
      />
      <Button
        size="sm"
        onClick={apply}
        isDisabled={!dirty}
        isLoading={mutation.isPending}
      >
        Apply
      </Button>
      {/* Jumps straight to the capture server's own editor, which is where zones and colour live. */}
      <Button
        as="a"
        size="sm"
        variant="outline"
        href={saved ? saved.replace(/\/+$/, "") : undefined}
        target="_blank"
        rel="noopener noreferrer"
        isDisabled={!saved}
      >
        Open
      </Button>
      <Text fontSize={"0.8rem"} opacity={dirty ? 0.9 : 0.55}>
        {dirty ? "unsaved" : saved ? "saved" : "not set"}
      </Text>
    </HStack>
  );
};

const ThemePicker = () => {
  // React Query setup
  const queryClient = useQueryClient();
  const themeTypesQuery = useQuery({
    queryKey: [],
    queryFn: getThemeTypes,
  });
  const wledOrchStateQuery = useQuery({
    queryKey: [wledOrchStateQueryKey],
    queryFn: getWledOrchState,
  });
  const invalidateState = () =>
    queryClient.invalidateQueries({ queryKey: [wledOrchStateQueryKey] });
  const changeThemeMutation = useMutation({
    mutationFn: setGroupTheme,
    onSuccess: invalidateState,
  });
  const changeSourceMutation = useMutation({
    mutationFn: putGroupSource,
    onSuccess: invalidateState,
  });

  const selectedGroupStore = useSelectedGroupStore();
  const selectedGroup = wledOrchStateQuery.data?.groups?.filter(
    (x) => x.id === selectedGroupStore.selectedGroup
  )[0];

  if (!wledOrchStateQuery.isSuccess) return <></>;

  const currentThemeType = selectedGroup?.theme
    ? readProperty(selectedGroup.theme, "$type")
    : undefined;
  // The groups last settings per theme type (kept server side), so picking a type again restores
  // them instead of resetting every parameter.
  const themeStash = readProperty(selectedGroup ?? {}, "themeStash") ?? {};

  const groupId = selectedGroup?.id ?? "";
  // A group driven by the capture server has no theme: the capture server paints those segments itself.
  const isScreenSource = selectedGroup?.source === "Screen";

  // Picking a theme also claims the group back from the capture server, so the two writers can never
  // both drive the same LEDs.
  const chooseTheme = (newTheme: unknown) => {
    if (isScreenSource) changeSourceMutation.mutate({ groupId, source: "Theme" });
    changeThemeMutation.mutate({ groupId, newTheme });
  };

  const fontSize = "1.2rem";
  return (
    <VStack spacing={3} align={"center"}>
      <HStack justifyContent={"center"} flexWrap={"wrap"}>
        <Text as="b" fontSize={fontSize}>
          {isScreenSource ? "The source of group" : "The theme of group"}{" "}
          '{selectedGroup?.name}' is{" "}
        </Text>
        <Menu>
          <MenuButton
            as={Button}
            fontSize={fontSize}
            paddingY={6}
            rightIcon={<ChevronDownIcon />}
          >
            {isScreenSource
              ? "Capture Server"
              : selectedGroup?.theme?.typeName ?? "None"}
          </MenuButton>
          <MenuList>
            {/* "None" (= no theme) is a valid state, e.g. a freshly created group starts without one. */}
            <MenuItem
              isDisabled={!isScreenSource && !selectedGroup?.theme}
              onClick={() => chooseTheme(null)}
            >
              None
            </MenuItem>
            {themeTypesQuery.data?.themes?.map((x) => {
              const stashedTheme = x.typeDiscriminator
                ? themeStash[x.typeDiscriminator]
                : undefined;
              const isCurrent =
                !isScreenSource && x.typeDiscriminator === currentThemeType;
              return (
                <MenuItem
                  key={x.name}
                  isDisabled={isCurrent}
                  onClick={() =>
                    // Restore this groups stashed settings for that type, only fall back to a fresh
                    // theme (server defaults) when it was never used.
                    chooseTheme(stashedTheme ?? { $type: x.typeDiscriminator })
                  }
                >
                  {x.name}
                  {stashedTheme && !isCurrent ? " (saved)" : ""}
                </MenuItem>
              );
            })}
            {/* Not a theme: the capture server grabs the screen and drives these segments directly. */}
            <MenuItem
              isDisabled={isScreenSource}
              onClick={() =>
                changeSourceMutation.mutate({ groupId, source: "Screen" })
              }
            >
              Capture Server
              {selectedGroup?.captureServerUrl && !isScreenSource ? " (saved)" : ""}
            </MenuItem>
          </MenuList>
        </Menu>
        <Text as="b" fontSize={fontSize}>
          .
        </Text>
      </HStack>
      {/* Only shown for the group that actually uses a capture server, like the theme's own parameters. */}
      {isScreenSource && (
        <CaptureServerField
          key={groupId}
          groupId={groupId}
          savedUrl={selectedGroup?.captureServerUrl}
        />
      )}
    </VStack>
  );
};

export default ThemePicker;
