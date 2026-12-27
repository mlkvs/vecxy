#type vertex

#version 330 core

layout(location = 0) in vec3 aPosition;
layout(location = 1) in vec3 aNormal;
layout(location = 2) in vec2 aTexCoord;
layout(location = 3) in vec4 aJoints;
layout(location = 4) in vec4 aWeights;
layout(location = 5) in vec2 aFaceCoordinate;

uniform mat4 uModel;
uniform mat4 uTransform;
uniform vec4 uDisplacementSphere;
uniform float uVerticalOffset;
uniform int uSkinningEnabled;
uniform mat4 uBones[64];

out vec3 vNormal;
out vec3 vWorldPosition;
out vec2 vTexCoord;
out vec2 vFaceCoordinate;

void main()
{
    mat4 skin = mat4(1.0);
    if (uSkinningEnabled != 0)
    {
        skin =
            uBones[int(aJoints.x)] * aWeights.x +
            uBones[int(aJoints.y)] * aWeights.y +
            uBones[int(aJoints.z)] * aWeights.z +
            uBones[int(aJoints.w)] * aWeights.w;
    }
    vec4 localPosition = skin * vec4(aPosition, 1.0);
    vec3 localNormal = uSkinningEnabled != 0
        ? transpose(inverse(mat3(skin))) * aNormal
        : aNormal;
    mat3 normalMatrix = transpose(inverse(mat3(uModel)));

    vNormal = normalMatrix * localNormal;
    vWorldPosition = (uModel * localPosition).xyz;
    if (uVerticalOffset != 0.0)
    {
        vec3 delta = vWorldPosition - uDisplacementSphere.xyz;
        float invR2 = 1.0 / (uDisplacementSphere.w * uDisplacementSphere.w);
        float weight = max(0.0, 1.0 - dot(delta, delta) * invR2);
        float offset = uVerticalOffset * weight * weight;
        localPosition.xyz += inverse(mat3(uModel)) * vec3(0.0, offset, 0.0);
        vWorldPosition.y += offset;
        vec3 slope = -4.0 * uVerticalOffset * weight * invR2 * delta;
        vNormal -= slope * (vNormal.y / max(0.001, 1.0 + slope.y));
    }
    vTexCoord = aTexCoord;
    vFaceCoordinate = aFaceCoordinate;

    gl_Position = uTransform * localPosition;
}

#type fragment

#version 330 core

in vec3 vNormal;
in vec3 vWorldPosition;
in vec2 vTexCoord;
in vec2 vFaceCoordinate;

uniform sampler2D uTexture;
uniform sampler2D uNormalTexture;
uniform sampler2D uMetallicRoughnessTexture;
uniform float uHasNormalTexture;
uniform float uHasMetallicRoughnessTexture;
uniform float uMetallicFactor;
uniform float uRoughnessFactor;
uniform vec4 uEmissiveColor;
uniform vec2 uTextureTiling;
uniform vec2 uTextureOffset;
uniform vec4 uColor;
uniform vec4 uTint;
uniform float uAlphaCutoff;
uniform int uFaceSpritesEnabled;
uniform sampler2D uFaceSprites;
uniform int uDecalEnabled;
uniform sampler2D uDecalTexture;
uniform mat4 uWorldToDecal;
uniform vec3 uDecalNormal;
uniform float uDecalFacing;
uniform float uDecalOpacity;
uniform vec3 uAmbientSkyColor;
uniform vec3 uAmbientGroundColor;
uniform float uSpecularStrength;
uniform vec3 uCameraPosition;
uniform float uExposure;
uniform int uFogEnabled;
uniform int uFogMode;
uniform vec3 uFogColor;
uniform float uFogStart;
uniform float uFogEnd;
uniform float uFogDensity;
uniform int uHeightFogEnabled;
uniform float uFogHeight;
uniform float uFogHeightFalloff;
uniform float uFogVolumetricStrength;

struct PointLight
{
    vec3 position;
    vec3 color;
    float intensity;
    float range;
};

struct SpotLight
{
    vec3 position;
    vec3 direction;
    vec3 color;
    float intensity;
    float range;
    float innerConeCos;
    float outerConeCos;
};

struct DirectionalLight
{
    vec3 direction;
    vec3 color;
    float intensity;
};

uniform int uPointLightCount;
uniform int uSpotLightCount;
uniform int uDirectionalLightCount;
uniform PointLight uPointLights[8];
uniform SpotLight uSpotLights[8];
uniform DirectionalLight uDirectionalLights[4];

out vec4 oColor;

uniform int uLinearOutput;
uniform int uSsaoEnabled;
uniform sampler2D uSsao;
uniform sampler2D uWorldDepth;
uniform int uDepthCullEnabled;
uniform vec2 uRenderSize;
uniform sampler2DArray uShadowTexture;
uniform int uShadowCount;
uniform mat4 uShadowMatrices[12]; // 4 directional and 8 spot lights
uniform int uDirectionalShadowMap[4];
uniform int uPointShadowMap[8];
uniform vec2 uPointShadowDepth[8];
uniform int uSpotShadowMap[8];
uniform float uShadowSoftness;
uniform float uShadowBias;
uniform float uShadowNormalBias;
uniform float uShadowDistance;

#ifdef VECXY_NATIVE_POINT_SHADOWS
#ifdef VECXY_POINT_CUBE_ARRAY
uniform samplerCubeArrayShadow uPointShadowsArray;
#else
uniform samplerCubeShadow uPointShadow0;
uniform samplerCubeShadow uPointShadow1;
uniform samplerCubeShadow uPointShadow2;
uniform samplerCubeShadow uPointShadow3;
#endif
uniform int uPointShadowSlots[8];

float pointShadowCompare(int slot, vec3 ray, float reference)
{
    if (reference <= 0.0) return 1.0;
    if (reference > 1.0) return 0.0;
#ifdef VECXY_POINT_CUBE_ARRAY
    return texture(uPointShadowsArray, vec4(ray, float(slot)), reference);
#else
    vec4 lookup = vec4(ray, reference);
    // Constant sampler indices remain compatible with OpenGL 3.3 / GLES 3.
    if (slot == 0) return textureGrad(uPointShadow0, lookup, vec3(0), vec3(0));
    if (slot == 1) return textureGrad(uPointShadow1, lookup, vec3(0), vec3(0));
    if (slot == 2) return textureGrad(uPointShadow2, lookup, vec3(0), vec3(0));
    return textureGrad(uPointShadow3, lookup, vec3(0), vec3(0));
#endif
}
#endif

int cubeFace(vec3 d)
{
    vec3 a = abs(d);
    if (a.x >= a.y && a.x >= a.z) return d.x >= 0.0 ? 0 : 1;
    if (a.y >= a.z) return d.y >= 0.0 ? 2 : 3;
    return d.z >= 0.0 ? 4 : 5;
}

// The same 90-degree projection as the six shadow cameras, without a
// dynamically indexed matrix multiplication for every PCF tap.
vec3 pointShadowProjection(vec3 ray, float inverseDistance, vec2 depth, out int face)
{
    face = cubeFace(ray);
    vec3 a = abs(ray);
    float major;
    vec2 uv;
    if (face == 0) { major = a.x; uv = vec2(-ray.z, -ray.y); }
    else if (face == 1) { major = a.x; uv = vec2(ray.z, -ray.y); }
    else if (face == 2) { major = a.y; uv = vec2(ray.x, ray.z); }
    else if (face == 3) { major = a.y; uv = vec2(ray.x, -ray.z); }
    else if (face == 4) { major = a.z; uv = vec2(ray.x, -ray.y); }
    else { major = a.z; uv = vec2(-ray.x, -ray.y); }
    return vec3(uv / major * 0.5 + 0.5,
        depth.x - depth.y * inverseDistance * length(ray) / major);
}

#ifdef VECXY_NATIVE_POINT_SHADOWS
float nativePointVisibility(int light, vec3 normal, vec3 lightDirection, float cameraDistance)
{
    int slot = uPointShadowSlots[light];
    if (slot < 0) return 1.0;
    float slope = 1.0 - max(dot(normal, lightDirection), 0.0);
    vec3 receiver = vWorldPosition + normal * (uShadowNormalBias * slope);
    vec3 delta = receiver - uPointLights[light].position;
    vec3 original = vWorldPosition - uPointLights[light].position;
    vec3 absoluteOriginal = abs(original);
    float faceDistance;
    if (absoluteOriginal.x >= absoluteOriginal.y && absoluteOriginal.x >= absoluteOriginal.z)
        faceDistance = original.x >= 0.0 ? delta.x : -delta.x;
    else if (absoluteOriginal.y >= absoluteOriginal.z)
        faceDistance = original.y >= 0.0 ? delta.y : -delta.y;
    else faceDistance = original.z >= 0.0 ? delta.z : -delta.z;
    if (faceDistance <= 0.0) return 1.0;
    vec2 depth = uPointShadowDepth[light];
    float centerDepth = depth.x - depth.y / faceDistance;
    if (centerDepth <= 0.0 || centerDepth >= 1.0) return 1.0;
    float inverseDistance = inversesqrt(dot(delta, delta));
    vec3 direction = delta * inverseDistance;
    vec3 tangent = normalize(cross(abs(lightDirection.y) < .99 ? vec3(0,1,0) : vec3(0,0,1), lightDirection));
    vec3 bitangent = cross(lightDirection, tangent);
    vec2 texel = 1.0 / vec2(textureSize(uShadowTexture, 0).xy);
    int count = uShadowSoftness <= 0.0 ? 1 : ((uShadowSoftness >= .75 && uShadowSoftness <= 1.5) ? 4 : 16);
    float visibility = 0.0;
    float bias = uShadowBias * (1.0 + 2.0 * slope);
    for (int tap = 0; tap < 16; ++tap)
    {
        if (tap >= count) break;
        vec2 offset = vec2(0);
        if (count == 4) offset = vec2((tap & 1) == 0 ? -.45 : .45, (tap & 2) == 0 ? -.45 : .45);
        else if (count == 16)
        {
            float phi = float(tap) * 2.39996323;
            offset = vec2(cos(phi), sin(phi)) * sqrt((float(tap) + .5) / 16.0);
        }
        offset *= uShadowSoftness * texel;
        vec3 ray = direction + 2.0 * (tangent * offset.x + bitangent * offset.y);
        vec3 absoluteRay = abs(ray);
        float major = max(absoluteRay.x, max(absoluteRay.y, absoluteRay.z));
        float reference = depth.x - depth.y * inverseDistance * length(ray) / major - bias;
        visibility += pointShadowCompare(slot, ray, reference);
    }
    float fade = smoothstep(uShadowDistance * .85, uShadowDistance, cameraDistance);
    return mix(visibility / float(count), 1.0, fade);
}
#endif

float lightVisibility(int type, int light, vec3 normal, vec3 lightDirection)
{
    float cameraDistance = length(uCameraPosition - vWorldPosition);
    if (cameraDistance >= uShadowDistance) return 1.0;
    if (uShadowCount == 0) return 1.0;
#ifdef VECXY_NATIVE_POINT_SHADOWS
    if (type == 1)
    {
#ifndef VECXY_POINT_CUBE_ARRAY
        if (uPointShadowSlots[light] < 4)
#endif
            return nativePointVisibility(light, normal, lightDirection, cameraDistance);
    }
#endif
    int map = type == 0 ? uDirectionalShadowMap[light] : (type == 1 ? uPointShadowMap[light] : uSpotShadowMap[light]);
    if (map < 0) return 1.0;
    int firstMap = map;
    float slope = 1.0 - max(dot(normal, lightDirection), 0.0);
    vec3 receiver = vWorldPosition + normal * (uShadowNormalBias * slope);
    vec3 p;
    if (type == 1)
    {
        vec3 delta = receiver - uPointLights[light].position;
        if (dot(delta, delta) < 1e-10) return 1.0;
        int face;
        p = pointShadowProjection(delta, inversesqrt(dot(delta, delta)), uPointShadowDepth[light], face);
    }
    else
    {
        vec4 clip = uShadowMatrices[type == 0 ? light : 4 + light] * vec4(receiver, 1.0);
        if (clip.w <= 0.0) return 1.0;
        p = clip.xyz / clip.w * 0.5 + 0.5;
        if (any(lessThanEqual(p.xy, vec2(0))) || any(greaterThanEqual(p.xy, vec2(1)))) return 1.0;
    }
    if (p.z <= 0.0 || p.z >= 1.0) return 1.0;
    float bias = uShadowBias * (1.0 + 2.0 * slope);
    vec2 texel = 1.0 / vec2(textureSize(uShadowTexture, 0).xy);
    float visibility = 0.0;
    vec3 shadowTangent = normalize(cross(abs(lightDirection.y) < 0.99 ? vec3(0,1,0) : vec3(0,0,1), lightDirection));
    vec3 shadowBitangent = cross(lightDirection, shadowTangent);
    vec3 pointDelta = type == 1 ? receiver - uPointLights[light].position : vec3(0,0,1);
    float pointInverseDistance = inversesqrt(dot(pointDelta, pointDelta));
    vec3 pointDirection = pointDelta * pointInverseDistance;
    // Fixed disk PCF gives stable soft edges; softness is measured in shadow texels.
    for (int tap = 0; tap < 16; ++tap)
    {
        float angle = float(tap) * 2.39996323;
        float radius = sqrt((float(tap) + 0.5) / 16.0) * uShadowSoftness;
        vec2 offset = vec2(cos(angle), sin(angle)) * radius * texel;
        vec3 samplePosition = vec3(p.xy + offset, p.z);
        int sampleMap = map;
        if (type == 1)
        {
            // Reproject taps across adjacent cube faces instead of clamping at a seam.
            vec3 ray = pointDirection + 2.0 * (shadowTangent * offset.x + shadowBitangent * offset.y);
            int face;
            samplePosition = pointShadowProjection(ray, pointInverseDistance, uPointShadowDepth[light], face);
            sampleMap = firstMap + face;
        }
        if (any(lessThan(samplePosition.xy,vec2(0))) || any(greaterThan(samplePosition.xy,vec2(1)))) visibility += 1.0;
        else visibility += samplePosition.z - bias <= texture(uShadowTexture, vec3(samplePosition.xy, float(sampleMap))).r ? 1.0 : 0.0;
    }
    visibility /= 16.0;
    float fade = smoothstep(uShadowDistance * 0.85, uShadowDistance, cameraDistance);
    return mix(visibility, 1.0, fade);
}

float computeRangeFalloff(float distanceToLight, float range)
{
    if (range <= 0.0)
        return 1.0 / max(distanceToLight * distanceToLight, 0.0001);

    float normalizedDistance = clamp(distanceToLight / range, 0.0, 1.0);
    float falloff = 1.0 - normalizedDistance * normalizedDistance;

    return (falloff * falloff) / max(distanceToLight * distanceToLight, 0.0001);
}

float computeBaseFogFactor(float distanceToCamera)
{
    if (uFogMode == 0)
    {
        return clamp(
            (distanceToCamera - uFogStart) /
            max(uFogEnd - uFogStart, 0.0001),
            0.0,
            1.0);
    }

    return clamp(
        1.0 - exp(-distanceToCamera * uFogDensity),
        0.0,
        1.0);
}

float computeHeightFogFactor(float worldY)
{
    if (uHeightFogEnabled == 0)
        return 1.0;

    float heightDelta = max(worldY - uFogHeight, 0.0);
    return exp(-heightDelta * uFogHeightFalloff);
}

vec3 applyNormalMap(vec3 geometricNormal, vec2 uv)
{
    if (uHasNormalTexture < 0.5)
        return normalize(geometricNormal);

    vec3 tangentNormal = texture(uNormalTexture, uv).xyz * 2.0 - 1.0;
    vec3 dp1 = dFdx(vWorldPosition);
    vec3 dp2 = dFdy(vWorldPosition);
    vec2 duv1 = dFdx(uv);
    vec2 duv2 = dFdy(uv);
    vec3 tangent = normalize(dp1 * duv2.y - dp2 * duv1.y);
    tangent = normalize(tangent - geometricNormal * dot(geometricNormal, tangent));
    vec3 bitangent = normalize(cross(geometricNormal, tangent));
    return normalize(mat3(tangent, bitangent, geometricNormal) * tangentNormal);
}

float distributionGgx(vec3 normal, vec3 halfVector, float roughness)
{
    float a = roughness * roughness;
    float a2 = a * a;
    float nDotH = max(dot(normal, halfVector), 0.0);
    float nDotH2 = nDotH * nDotH;
    float denominator = nDotH2 * (a2 - 1.0) + 1.0;
    return a2 / max(3.14159265 * denominator * denominator, 0.0001);
}

float geometrySchlickGgx(float nDotDirection, float roughness)
{
    float k = (roughness + 1.0);
    k = k * k / 8.0;
    return nDotDirection / max(nDotDirection * (1.0 - k) + k, 0.0001);
}

float geometrySmith(
    vec3 normal,
    vec3 viewDirection,
    vec3 lightDirection,
    float roughness)
{
    float nDotV = max(dot(normal, viewDirection), 0.0);
    float nDotL = max(dot(normal, lightDirection), 0.0);
    return
        geometrySchlickGgx(nDotV, roughness) *
        geometrySchlickGgx(nDotL, roughness);
}

vec3 fresnelSchlick(float cosine, vec3 f0)
{
    return f0 + (1.0 - f0) * pow(1.0 - cosine, 5.0);
}

vec3 evaluateDirectLight(
    vec3 normal,
    vec3 viewDirection,
    vec3 lightDirection,
    vec3 radiance,
    vec3 baseColor,
    float metallic,
    float roughness)
{
    float nDotL = max(dot(normal, lightDirection), 0.0);
    float nDotV = max(dot(normal, viewDirection), 0.0);
    if (nDotL <= 0.0 || nDotV <= 0.0)
        return vec3(0.0);

    vec3 halfVector = normalize(viewDirection + lightDirection);
    vec3 f0 = mix(vec3(0.04), baseColor, metallic);
    vec3 fresnel = fresnelSchlick(
        max(dot(halfVector, viewDirection), 0.0),
        f0);
    float distribution = distributionGgx(normal, halfVector, roughness);
    float geometry = geometrySmith(
        normal,
        viewDirection,
        lightDirection,
        roughness);
    vec3 specular =
        distribution * geometry * fresnel /
        max(4.0 * nDotV * nDotL, 0.0001);

    // Fresnel-reflected energy is unavailable to the diffuse lobe. Metals do
    // not have a diffuse component, so this also keeps the BRDF conservative.
    vec3 diffuseWeight = (vec3(1.0) - fresnel) * (1.0 - metallic);
    vec3 diffuse = diffuseWeight * baseColor / 3.14159265;
    return (diffuse + specular) * radiance * nDotL;
}

void main()
{
    // Reject fully hidden surfaces before the expensive lighting/PCF work.
    // Leave the normal depth test in charge of ties and transparent surfaces.
    if (uDepthCullEnabled != 0 && gl_FragCoord.z >
        texture(uWorldDepth, gl_FragCoord.xy / uRenderSize).r + 2.0 / 16777215.0)
        discard;
    bool decal = uDecalEnabled != 0;
    vec2 uv = vTexCoord * uTextureTiling + uTextureOffset;
    vec4 textureColor;
    vec4 tint;
    vec4 face = vec4(0.0);
    if (decal)
    {
        vec3 surfaceNormal = normalize(cross(dFdx(vWorldPosition), dFdy(vWorldPosition)));
        vec3 projected = (uWorldToDecal * vec4(vWorldPosition, 1.0)).xyz;
        if (dot(surfaceNormal, uDecalNormal) < uDecalFacing ||
            any(greaterThan(abs(projected), vec3(0.5))))
            discard;
        textureColor = texture(uDecalTexture, vec2(projected.x + 0.5, 0.5 - projected.y));
        tint = vec4(1.0, 1.0, 1.0, uDecalOpacity);
    }
    else
    {
        textureColor = texture(uTexture, uv);
        if (uFaceSpritesEnabled != 0 && all(greaterThanEqual(vFaceCoordinate, vec2(0.0))) &&
            all(lessThanEqual(vFaceCoordinate, vec2(1.0))))
            face = texture(uFaceSprites, vFaceCoordinate);
        tint = uColor * uTint;
    }

    float alpha = textureColor.a * tint.a;
    if (alpha < (decal ? 0.001 : uAlphaCutoff))
        discard;

    vec3 baseColor = pow(textureColor.rgb, vec3(2.2)) * tint.rgb;
    if (face.a > 0.0)
        baseColor = mix(baseColor, pow(face.rgb / face.a, vec3(2.2)) * uTint.rgb, face.a);
    float metallic = decal ? 0.0 : clamp(uMetallicFactor, 0.0, 1.0);
    float roughness = decal ? 0.85 : clamp(uRoughnessFactor, 0.04, 1.0);
    if (!decal && uHasMetallicRoughnessTexture >= 0.5)
    {
        vec4 mr = texture(uMetallicRoughnessTexture, uv);
        metallic *= mr.b;
        roughness *= mr.g;
        roughness = clamp(roughness, 0.04, 1.0);
    }
    vec3 normal = normalize(vNormal);
    if (!decal)
        normal = applyNormalMap(normal, uv);
    if (!gl_FrontFacing)
        normal = -normal;

    vec3 viewVector = uCameraPosition - vWorldPosition;
    vec3 viewDirection = length(viewVector) > 0.0
        ? normalize(viewVector)
        : vec3(0.0, 0.0, 1.0);
    float upFactor = clamp(normal.y * 0.5 + 0.5, 0.0, 1.0);
    vec3 ambientLighting = mix(
        uAmbientGroundColor,
        uAmbientSkyColor,
        upFactor);
    vec3 directLighting = vec3(0.0);
    vec3 inScattering = vec3(0.0);
    bool scatter = uFogEnabled != 0 && uFogVolumetricStrength > 0.0;

    for (int i = 0; i < uDirectionalLightCount; ++i)
    {
        vec3 lightDirection = normalize(-uDirectionalLights[i].direction);
        if (scatter) inScattering += uDirectionalLights[i].color * uDirectionalLights[i].intensity;
        if (dot(normal, lightDirection) <= 0.0 || uDirectionalLights[i].intensity <= 0.0) continue;
        vec3 radiance =
            uDirectionalLights[i].color *
            uDirectionalLights[i].intensity * lightVisibility(0, i, normal, lightDirection);
        directLighting += evaluateDirectLight(
            normal,
            viewDirection,
            lightDirection,
            radiance,
            baseColor,
            metallic,
            roughness);
    }

    for (int i = 0; i < uPointLightCount; ++i)
    {
        vec3 toLight = uPointLights[i].position - vWorldPosition;
        float distanceToLight = length(toLight);
        vec3 lightDirection = distanceToLight > 0.0
            ? toLight / distanceToLight
            : vec3(0.0, 1.0, 0.0);

        float attenuation = computeRangeFalloff(distanceToLight, uPointLights[i].range);
        if (scatter) inScattering += uPointLights[i].color * uPointLights[i].intensity * attenuation;
        if (attenuation <= 0.0 || dot(normal, lightDirection) <= 0.0 || uPointLights[i].intensity <= 0.0) continue;
        vec3 radiance =
            uPointLights[i].color *
            uPointLights[i].intensity *
            attenuation * lightVisibility(1, i, normal, lightDirection);
        directLighting += evaluateDirectLight(
            normal,
            viewDirection,
            lightDirection,
            radiance,
            baseColor,
            metallic,
            roughness);
    }

    for (int i = 0; i < uSpotLightCount; ++i)
    {
        vec3 toLight = uSpotLights[i].position - vWorldPosition;
        float distanceToLight = length(toLight);
        vec3 lightDirection = distanceToLight > 0.0
            ? toLight / distanceToLight
            : vec3(0.0, 1.0, 0.0);

        float spotCos = dot(-lightDirection, normalize(uSpotLights[i].direction));
        float cone = smoothstep(
            uSpotLights[i].outerConeCos,
            max(uSpotLights[i].innerConeCos, uSpotLights[i].outerConeCos + 0.00001),
            spotCos);

        if (cone <= 0.0)
            continue;

        float attenuation =
            computeRangeFalloff(distanceToLight, uSpotLights[i].range) * cone;
        if (scatter) inScattering += uSpotLights[i].color * uSpotLights[i].intensity * attenuation;
        if (attenuation <= 0.0 || dot(normal, lightDirection) <= 0.0 || uSpotLights[i].intensity <= 0.0) continue;
        vec3 radiance =
            uSpotLights[i].color *
            uSpotLights[i].intensity *
            attenuation * lightVisibility(2, i, normal, lightDirection);
        directLighting += evaluateDirectLight(
            normal,
            viewDirection,
            lightDirection,
            radiance,
            baseColor,
            metallic,
            roughness);
    }

    // Approximate image-based lighting from the sky/ground environment. This
    // gives metal surfaces a stable reflection even when no reflection probe
    // is present in the scene.
    vec3 reflectedEnvironment = mix(uAmbientGroundColor, uAmbientSkyColor,
        clamp(reflect(-viewDirection, normal).y * 0.5 + 0.5, 0.0, 1.0));
    vec3 environmentSpecular = reflectedEnvironment * fresnelSchlick(
        max(dot(normal, viewDirection), 0.0),
        mix(vec3(0.04), baseColor, metallic)) * (1.0 - roughness) * uSpecularStrength * 4.0;
    vec3 indirectDiffuse = baseColor * ambientLighting * (1.0 - metallic);
    float ao = uSsaoEnabled != 0 ? texture(uSsao, gl_FragCoord.xy / uRenderSize).r : 1.0;
    vec3 litColor =
        ((indirectDiffuse + environmentSpecular) * ao + directLighting + (decal ? vec3(0.0) : uEmissiveColor.rgb)) *
        uExposure;
    vec3 mapped = vec3(1.0) - exp(-litColor);
    vec3 gammaCorrected = uLinearOutput != 0 ? litColor : pow(mapped, vec3(1.0 / 2.2));

    if (uFogEnabled != 0)
    {
        float distanceToCamera = length(uCameraPosition - vWorldPosition);
        float fogFactor =
            computeBaseFogFactor(distanceToCamera) *
            computeHeightFogFactor(vWorldPosition.y);

        vec3 fogColor = uLinearOutput != 0 ? pow(max(uFogColor, vec3(0)), vec3(2.2)) : uFogColor;

        if (uFogVolumetricStrength > 0.0)
        {
            fogColor += inScattering * uExposure * uFogVolumetricStrength;
        }

        gammaCorrected = mix(
            gammaCorrected,
            fogColor,
            fogFactor);
    }

    oColor = vec4(
        gammaCorrected,
        alpha);
}
