using System;

namespace SkadiNet
{
    internal readonly struct ZdoIdKey : IEquatable<ZdoIdKey>
    {
        internal readonly long UserId;
        internal readonly uint Id;

        internal ZdoIdKey(long userId, uint id)
        {
            UserId = userId;
            Id = id;
        }

        public bool Equals(ZdoIdKey other)
        {
            return UserId == other.UserId &&
                   Id == other.Id;
        }

        public override bool Equals(object obj)
        {
            return obj is ZdoIdKey other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = 17;
                hash = hash * 31 + UserId.GetHashCode();
                hash = hash * 31 + Id.GetHashCode();
                return hash;
            }
        }
    }
}
