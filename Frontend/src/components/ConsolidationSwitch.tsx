import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  getWledOrchState,
  setConsolidateDimming,
  wledOrchStateQueryKey,
} from "../hooks/useWledOrchApi";
import { IoBulb, IoBulbOutline } from "react-icons/io5";

/**
 * Toggles splitting dim scenes into a lower global WLED brightness. With it on, dim colors are lifted
 * to full range first, so a dim orange stays orange instead of collapsing into rgb(1,0,0) red. The
 * server switches modes safely (the brightness is only raised once the unlifted colors are on the
 * strip), so it can be flipped while the strips are running.
 */
const ConsolidationSwitch = () => {
  // React Query setup
  const queryClient = useQueryClient();
  const wledOrchStateQuery = useQuery({
    queryKey: [wledOrchStateQueryKey],
    queryFn: getWledOrchState,
  });
  const setConsolidateDimmingMutation = useMutation({
    mutationFn: setConsolidateDimming,
    onSuccess: () => {
      queryClient.invalidateQueries({ queryKey: [wledOrchStateQueryKey] });
    },
  });
  const enabled = wledOrchStateQuery.data?.consolidateDimmingIntoBrightness;

  return (
    <button
      style={{ border: "none", background: "none", outline: "none" }}
      title={
        enabled
          ? "Dim scenes keep their hue (dimming is split into the global brightness)"
          : "Dimming is carried by the colors alone"
      }
      onClick={() =>
        setConsolidateDimmingMutation.mutate({ newValue: !enabled })
      }
    >
      {!wledOrchStateQuery.isSuccess && (
        <IoBulbOutline size={25} color="gray" />
      )}
      {wledOrchStateQuery.isSuccess && enabled && (
        <IoBulb size={25} color="#f6c445" />
      )}
      {wledOrchStateQuery.isSuccess && !enabled && <IoBulbOutline size={25} />}
    </button>
  );
};

export default ConsolidationSwitch;
