namespace Microsoft.Accordant.ModelChecking.Symbolic
{
    /// <summary>
    /// Convenience access to a default <see cref="LtlAlgebra{TPred}"/> for
    /// the common case of <see cref="IStatePredicate"/> predicates over
    /// model-program states.
    /// </summary>
    public static class LtlAlgebra
    {
        /// <summary>
        /// Default LTL algebra over <see cref="IStatePredicate"/>. The
        /// underlying EBA is resolved on each access through
        /// <see cref="StatePropEbaProvider.Default"/> so that backends
        /// registered after type-load (e.g. via module initializers) take
        /// effect.
        /// </summary>
        public static LtlAlgebra<IStatePredicate> Default
            => new LtlAlgebra<IStatePredicate>(StatePropEbaProvider.Default);
    }
}
