namespace LandfillParks514 {
    // Pure policy shared by the city adapter and the offline regression tests.
    internal static class ParkSafety {
        internal const int Schema = 2, Placing = 1, Built = 2, Removing = 3, Interrupted = 4;
        internal const int MaxDraft = 2*1024*1024;
        internal static int FreeSlot(int kind,System.Collections.Generic.IEnumerable<int> used){
            if(kind<0||kind>1)return 0;
            var slots=new System.Collections.Generic.HashSet<int>(used);
            return !slots.Contains(kind+1)?kind+1:!slots.Contains(kind+4)?kind+4:0;
        }
        internal static bool CanRead(int version, int kind, int phase, int bytes, int expectedBytes,
                                     int members, int expectedMembers) =>
            version == Schema && (kind == 0 || kind == 1) && phase == Built &&
            bytes > 0 && bytes <= MaxDraft && bytes == expectedBytes &&
            members >= 3 && members == expectedMembers;
        internal static bool RollbackAllowed(bool paused,bool sameFrame,bool pathPending,bool plantPending,bool fencePending,bool idle) =>
            paused && sameFrame && idle && !pathPending && !plantPending && !fencePending;
        internal static bool Exclusive<T>(System.Collections.Generic.IEnumerable<T> candidates,
                                          System.Collections.Generic.IEnumerable<T> other){
            var claimed=new System.Collections.Generic.HashSet<T>(other);
            foreach(var item in candidates)if(!claimed.Add(item))return false;
            return true;
        }
        internal static bool WaitForVerification(int frames, int hidden) =>
            frames < (hidden > 0 ? 980 : 320);
    }
}
