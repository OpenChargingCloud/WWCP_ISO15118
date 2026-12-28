/*
 * Copyright (c) 2021-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of WWCP ISO/IEC 15118 <https://github.com/OpenChargingCloud/WWCP_ISO15118>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

namespace cloud.charging.open.protocols.ISO15118.EXI.SourceGenerator.Grammar
{
    /// <summary>A signable element that gets an EXI fragment encoder/decoder: its fragment-grammar
    /// event code and the generated type that carries its content.</summary>
    /// <param name="Relaxed">Set when the element's name has several types and its content therefore
    /// cannot be encoded with the grammar of any one of them.</param>
    internal sealed record FragmentPlan(string ElementName, string TypeName, int EventCode,
                                        RelaxedFragmentPlan? Relaxed = null);

    /// <summary>The event codes of a string element with attributes under the Schema-informed Element
    /// Fragment Grammar (EXI 1.0 §8.5.3).</summary>
    /// <param name="AttributeEventCodes">One per attribute, in the order of the type's attributes.</param>
    /// <param name="ValueEventCode">CH, while attributes may still follow.</param>
    /// <param name="StartBits">The width of the event codes up to and including the value.</param>
    /// <param name="EndEventCode">EE, after the value.</param>
    /// <param name="ContentBits">The width of the event codes after the value.</param>
    internal sealed record RelaxedFragmentPlan(System.Collections.Generic.IReadOnlyList<int> AttributeEventCodes,
                                               int ValueEventCode,
                                               int StartBits,
                                               int EndEventCode,
                                               int ContentBits);
}
