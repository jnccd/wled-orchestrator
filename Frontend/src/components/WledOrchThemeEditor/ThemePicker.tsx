import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  getThemeTypes,
  getWledOrchState,
  putCaptureServerUrl,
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
  const changeCaptureServerMutation = useMutation({
    mutationFn: putCaptureServerUrl,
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
    if (isScreenSource)
      changeSourceMutation.mutate({ groupId, source: "Theme" });
    changeThemeMutation.mutate({ groupId, newTheme });
  };

  const fontSize = "1.2rem";
  return (
    <VStack spacing={3} align={"center"}>
      <HStack justifyContent={"center"} flexWrap={"wrap"}>
        <Text as="b" fontSize={fontSize}>
          The theme of group '{selectedGroup?.name}' is{" "}
        </Text>
        <Menu>
          <MenuButton
            as={Button}
            fontSize={fontSize}
            paddingY={6}
            rightIcon={<ChevronDownIcon />}
          >
            {isScreenSource
              ? "Screen (capture server)"
              : selectedGroup?.theme?.typeName ?? "None"}
          </MenuButton>
          <MenuList>
            {/* "None" (= no theme) is a valid state, e.g. a freshly created group starts without one. */}
            <MenuItem isDisabled={!isScreenSource && !selectedGroup?.theme} onClick={() => chooseTheme(null)}>
              None
            </MenuItem>
            {themeTypesQuery.data?.themes?.map((x) => {
              const stashedTheme = x.typeDiscriminator
                ? themeStash[x.typeDiscriminator]
                : undefined;
              const isCurrent = !isScreenSource && x.typeDiscriminator === currentThemeType;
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
              onClick={() => changeSourceMutation.mutate({ groupId, source: "Screen" })}
            >
              Screen (capture server)
            </MenuItem>
          </MenuList>
        </Menu>
        <Text as="b" fontSize={fontSize}>
          .
        </Text>
      </HStack>
      <HStack spacing={2}>
        <Text fontSize={"0.9rem"} opacity={0.8}>
          Capture server:
        </Text>
        <Input
          size="sm"
          width={"18rem"}
          placeholder="http://127.0.0.1:7800"
          defaultValue={wledOrchStateQuery.data?.captureServerUrl ?? ""}
          onBlur={(e) => {
            const url = e.target.value.trim();
            if (url !== (wledOrchStateQuery.data?.captureServerUrl ?? ""))
              changeCaptureServerMutation.mutate({ url: url || null });
          }}
        />
      </HStack>
    </VStack>
  );
};

export default ThemePicker;
