import { Box, HStack, Text, useColorMode } from "@chakra-ui/react";
import ColorModeSwitch from "./ColorModeSwitch";
import WledOrchActivationSwitch from "./WledOrchActivationSwitch";
import ConsolidationSwitch from "./ConsolidationSwitch";
import { useMaxPageWidthStore } from "../hooks/useLocalStore";
import { usePageWidthThreshold } from "../hooks/usePageWidthThreshold";

/** Height of the fixed bar; also reserved below it so content starts underneath. */
export const NAVBAR_HEIGHT = "100px";

const NavBar = () => {
  const height = NAVBAR_HEIGHT;
  const navbarId = "navbar-container";
  const maxPageWidthStore = useMaxPageWidthStore();
  const textPageWidthThreshold = usePageWidthThreshold(440);

  const { colorMode } = useColorMode();
  const color =
    colorMode === "light" ? "rgba(255,255,255,.8)" : "rgba(24, 30, 41,.8)";

  return (
    <>
      <HStack
        id={navbarId}
        position={"fixed"}
        maxWidth={"100vw"}
        minHeight={height}
        top={0}
        left={0}
        right={0}
        paddingX={20}
        paddingY={6}
        justifyContent={"center"}
        boxShadow={"0 7px 25px " + color}
        backdropFilter={"auto"}
        backdropBlur={"4px"}
        backgroundColor={color}
        zIndex={999}
      >
        <HStack
          width={"100%"}
          maxWidth={maxPageWidthStore.maxPageWidth}
          justifyContent={"space-between"}
        >
          <Text fontSize={textPageWidthThreshold ? "1.333rem" : "1.067rem"}>
            Wled Orchestrator
          </Text>
          <HStack gap={5}>
            <ConsolidationSwitch />
            <ColorModeSwitch></ColorModeSwitch>
            <WledOrchActivationSwitch></WledOrchActivationSwitch>
          </HStack>
        </HStack>
      </HStack>
      <Box minHeight={height}></Box>
    </>
  );
};

export default NavBar;
