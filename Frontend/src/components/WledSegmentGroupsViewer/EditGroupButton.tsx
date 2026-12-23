import EditButton from "../EditButton";
import {
  Button,
  Divider,
  FormLabel,
  HStack,
  Input,
  useToast,
  VStack,
} from "@chakra-ui/react";
import React from "react";
import { useMutation, useQueryClient } from "@tanstack/react-query";
import {
  deleteGroup,
  duplicateGroup,
  LedSegmentGroup,
  renameGroup,
  wledOrchStateQueryKey,
} from "../../hooks/useWledOrchApi";
import { AxiosError } from "axios";
import { useSelectedGroupStore } from "../../hooks/useLocalStore";

interface Props {
  group: LedSegmentGroup;
}

const EditGroupButton = ({ group }: Props) => {
  const inputId = "name-input-" + group.id;
  const toast = useToast();

  // React Query setup
  const queryClient = useQueryClient();
  const renameGroupMutation = useMutation({
    mutationFn: renameGroup,
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: [wledOrchStateQueryKey] });
    },
  });
  const deleteGroupMutation = useMutation({
    mutationFn: deleteGroup,
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: [wledOrchStateQueryKey] });
    },
  });
  const duplicateGroupMutation = useMutation({
    mutationFn: duplicateGroup,
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: [wledOrchStateQueryKey] });
    },
  });
  const selectedGroupStore = useSelectedGroupStore();

  const showError = (error: unknown) => {
    toast.closeAll();
    toast({
      title: ((error as AxiosError).response?.data as string) ?? "Error!",
      status: "error",
      position: "top",
      variant: "left-accent",
      isClosable: true,
    });
  };

  const inputSubmit = (newName: string, onClose: () => void) => {
    if (!group || !group.id) {
      console.log("group null??");
      return;
    }
    renameGroupMutation.mutate({
      groupId: group.id,
      newName: newName,
    });

    onClose();
  };

  return (
    <EditButton
      buttonStyle={{ marginRight: "4px" }}
      children={(_a, _b, onClose, firstFieldRef) => {
        return (
          <VStack alignItems={"left"}>
            <FormLabel textAlign={"left"} htmlFor={inputId}>
              Name:
            </FormLabel>
            <HStack>
              <Input
                id={inputId}
                ref={firstFieldRef}
                defaultValue={group.name ?? ""}
                onKeyDown={(e: React.KeyboardEvent<HTMLInputElement>) => {
                  if (e.key === "Enter") {
                    const newName = (e.target as HTMLInputElement).value;
                    inputSubmit(newName, onClose);
                  }
                }}
              />
              <Button
                onClick={() => {
                  const newName = (
                    document.getElementById(inputId) as HTMLInputElement
                  ).value;
                  inputSubmit(newName, onClose);
                }}
              >
                Submit
              </Button>
            </HStack>
            <Divider marginY={2} width="90%" marginX="auto" opacity={1} />
            <HStack width="100%" spacing={2}>
              <Button
                flex={1}
                isLoading={duplicateGroupMutation.isPending}
                onClick={() =>
                  duplicateGroupMutation.mutate(
                    {
                      groupId: group.id ?? "",
                    },
                    {
                      onError: showError,
                      onSuccess: (newGroupId) => {
                        // Jump to the copy so its settings can be changed right away.
                        if (newGroupId) selectedGroupStore.selectNew(newGroupId);
                        onClose();
                      },
                    }
                  )
                }
              >
                Duplicate
              </Button>
              <Button
                flex={1}
                colorScheme="red"
                onClick={() =>
                  deleteGroupMutation.mutate(
                    {
                      groupId: group.id ?? "",
                    },
                    {
                      onError: showError,
                    }
                  )
                }
              >
                Delete
              </Button>
            </HStack>
          </VStack>
        );
      }}
    ></EditButton>
  );
};

export default EditGroupButton;
